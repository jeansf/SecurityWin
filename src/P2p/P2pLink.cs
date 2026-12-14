using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SecurityWin.P2p
{
    /// <summary>
    /// Túnel UDP direto com o aparelho (NAT furado), usado quando ele não tem porta UPnP.
    ///
    /// 1. Pedido de conexão (1004) ao servidor pelo socket do túnel; o servidor responde (1005) e
    ///    repassa ao aparelho, que manda o pedido dele (com IP público/local e portas) pelo nosso
    ///    socket principal (ver <see cref="P2pCloud"/>).
    /// 2. "Hello" (2000) para os endereços do aparelho a cada 500 ms; quem recebe devolve 2001. Com o
    ///    2001 (ou o primeiro pacote vdt) do aparelho, o túnel está de pé; mandamos 2002.
    /// 3. Por cima vai o <see cref="VdtStream"/> e, dentro dele, quadros
    ///    <c>[u16 canal][u16 tipo][u32 tamanho]</c> (little-endian). Canal 0xffff é controle:
    ///    0xff01 abre um canal para 127.0.0.1:porta no aparelho e 0xff02 fecha.
    /// </summary>
    internal sealed class P2pLink : IDisposable
    {
        const ushort MsgHello = 2000, MsgHelloReply = 2001, MsgPeerHeartbeat = 2002, MsgPeerClose = 2004;
        const ushort CtrlChannel = 0xffff, CtrlOpen = 0xff01, CtrlClose = 0xff02;
        const int FrameHeader = 8;

        readonly P2pCloud _cloud;
        readonly string _serial;
        readonly Socket _sock;
        readonly Thread _rx, _timer;
        readonly uint _msgId;
        readonly object _gate = new object();
        readonly ManualResetEventSlim _evConnectReply = new ManualResetEventSlim(false);
        readonly ManualResetEventSlim _evDevice = new ManualResetEventSlim(false);
        readonly ManualResetEventSlim _evUp = new ManualResetEventSlim(false);
        readonly List<IPEndPoint> _candidates = new List<IPEndPoint>();
        readonly Dictionary<ushort, Channel> _channels = new Dictionary<ushort, Channel>();

        uint _connectRet;
        byte[]? _device;            // pedido 1004 do aparelho
        IPEndPoint? _peer;          // endereço que respondeu
        VdtStream? _vdt;
        ushort _nextChannel = 1;
        volatile bool _closed;

        // remontagem dos quadros que chegam pelo vdt
        byte[] _acc = new byte[65536];
        int _accLen;

        sealed class Channel
        {
            public ushort Id;
            public Socket Local = null!;
        }

        P2pLink(P2pCloud cloud, string serial)
        {
            _cloud = cloud;
            _serial = serial;
            _msgId = (Wire.Random32() % 65534) + 1;
            _sock = P2pCloud.NewUdpSocket();
            _rx = new Thread(ReceiveLoop) { IsBackground = true, Name = "P2P túnel" };
            _timer = new Thread(TimerLoop) { IsBackground = true, Name = "P2P relógio" };
        }

        /// <summary>true enquanto o túnel estiver de pé.</summary>
        public bool Alive => !_closed && _vdt != null && !_vdt.Closed;

        /// <summary>Sobe o túnel com o aparelho; null se não deu (aparelho offline, NAT impossível…).</summary>
        public static P2pLink? Open(P2pCloud cloud, string serial, string passwd)
        {
            var link = new P2pLink(cloud, serial);
            try
            {
                if (link.Connect(passwd)) return link;
            }
            catch (Exception ex) { Log.Error(ex); }
            link.Dispose();
            return null;
        }

        bool Connect(string passwd)
        {
            var server = _cloud.Server;
            if (server == null) return false;
            _cloud.AddPending(_msgId, dev => { lock (_gate) _device ??= dev; _evDevice.Set(); });
            _rx.Start();
            try
            {
                // 1) Pedido de conexão
                ushort localPort = (ushort)((IPEndPoint)_sock.LocalEndPoint!).Port;
                byte[] req = _cloud.BuildConnect(_msgId, _serial, localPort, passwd);
                for (int i = 0; i < 3 && !_evConnectReply.IsSet; i++)
                {
                    SendTo(req, req.Length, server);
                    _evConnectReply.Wait(1500);
                }
                if (!_evConnectReply.IsSet) { Log.Info("P2P: servidor não respondeu ao pedido de conexão"); return false; }
                if (_connectRet != 1) { Log.Info("P2P: aparelho indisponível na nuvem (ret " + _connectRet + ")"); return false; }
                if (!_evDevice.Wait(8000)) { Log.Info("P2P: o aparelho não respondeu ao pedido de conexão"); return false; }

                // 2) Endereços do aparelho: público (porta e porta+1) e local
                byte[] dev;
                lock (_gate) dev = _device!;
                var targets = new List<(IPEndPoint ep, uint type)>();
                ushort pubPort = Wire.U16(dev, 0xe0), lanPort = Wire.U16(dev, 0xe2);
                if (IPAddress.TryParse(Wire.Str(dev, 0xe4, 100), out var lan) && lanPort != 0)
                    targets.Add((new IPEndPoint(lan, lanPort), 1));
                if (IPAddress.TryParse(Wire.Str(dev, 0xd0, 16), out var pub) && pubPort != 0)
                {
                    targets.Add((new IPEndPoint(pub, pubPort), 2));
                    if (pubPort < 65535) targets.Add((new IPEndPoint(pub, pubPort + 1), 2));
                }
                if (targets.Count == 0) { Log.Info("P2P: o aparelho não informou endereço"); return false; }
                lock (_gate) foreach (var t in targets) _candidates.Add(t.ep);

                // 3) Hello até alguém responder (~10 s)
                _timer.Start();
                for (int round = 0; round < 20 && !_evUp.IsSet && !_closed; round++)
                {
                    foreach (var (ep, type) in targets) SendTo(BuildHello(ep, type, (uint)round), 184, ep);
                    _evUp.Wait(500);
                }
                if (!_evUp.IsSet) { Log.Info("P2P: não foi possível furar o NAT até o aparelho"); return false; }
                return true;
            }
            finally
            {
                _cloud.RemovePending(_msgId);
            }
        }

        byte[] BuildHello(IPEndPoint to, uint destType, uint snum)
        {
            var p = new byte[184];
            Wire.PutHeader(p, MsgHello);
            Wire.PutU32(p, 4, _msgId);
            Wire.PutStr(p, 0x08, 100, _cloud.Uuid);
            Wire.PutU32(p, 0x6c, snum);
            Wire.PutU32(p, 0x70, Wire.Version);
            Wire.PutU32(p, 0x74, 1);          // 1 = pedido, 0 = resposta
            Wire.PutU32(p, 0x78, destType);   // 1 = rede local, 2 = internet
            Wire.PutStr(p, 0x7c, 60, to.Address + ":" + to.Port);
            return p;
        }

        void SendTo(byte[] buf, int len, IPEndPoint ep)
        {
            try { _sock.SendTo(buf, 0, len, SocketFlags.None, ep); }
            catch (Exception) { /* rede fora: o vdt percebe e fecha */ }
        }

        void ReceiveLoop()
        {
            var buf = new byte[65536];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (!_closed)
            {
                int n;
                try { n = _sock.ReceiveFrom(buf, ref from); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (_closed) return; continue; }
                try { Handle(buf, n, (IPEndPoint)from); }
                catch (Exception ex) { Log.Error(ex); }
            }
        }

        bool IsCandidate(IPEndPoint ep)
        {
            lock (_gate)
            {
                if (_peer != null) return _peer.Equals(ep);
                foreach (var c in _candidates) if (c.Address.Equals(ep.Address)) return true;
                return false;
            }
        }

        void Handle(byte[] b, int n, IPEndPoint from)
        {
            if (VdtStream.Matches(b, n))
            {
                if (_vdt == null && IsCandidate(from)) Establish(from);
                var vdt = _vdt;
                if (vdt != null && from.Equals(_peer)) vdt.OnPacket(b, n);
                return;
            }
            switch (Wire.MsgId(b, n))
            {
                case P2pCloud.MsgConnectReply when n >= 12:
                    if (Wire.U32(b, 4) == _msgId)
                    {
                        _connectRet = Wire.U32(b, 8);
                        _evConnectReply.Set();
                    }
                    break;
                case MsgHello when n >= 184:
                    if (!string.Equals(Wire.Str(b, 8, 100), _serial, StringComparison.OrdinalIgnoreCase)) break;
                    lock (_gate) if (_peer == null && !_candidates.Contains(from)) _candidates.Add(from);
                    // Resposta = o mesmo pacote com nosso msgid/uuid e "resposta"
                    var r = new byte[184];
                    Buffer.BlockCopy(b, 0, r, 0, 184);
                    Wire.PutHeader(r, MsgHelloReply);
                    Wire.PutU32(r, 4, _msgId);
                    Array.Clear(r, 8, 100);
                    Wire.PutStr(r, 8, 100, _cloud.Uuid);
                    Wire.PutU32(r, 0x70, Wire.Version);
                    Wire.PutU32(r, 0x74, 0);
                    SendTo(r, r.Length, from);
                    break;
                case MsgHelloReply when n >= 184:
                    if (string.Equals(Wire.Str(b, 8, 100), _serial, StringComparison.OrdinalIgnoreCase) && Wire.U32(b, 0x74) == 0)
                        Establish(from);
                    break;
                case MsgPeerHeartbeat:
                    if (IsCandidate(from)) Establish(from);
                    break;
                case MsgPeerClose:
                    if (from.Equals(_peer)) _vdt?.Close(false);
                    break;
            }
        }

        void Establish(IPEndPoint peer)
        {
            lock (_gate)
            {
                if (_vdt != null || _closed) return;
                _peer = peer;
                _vdt = new VdtStream((p, len) => SendTo(p, len, peer), OnStreamData);
                _vdt.OnClosed += () => CloseChannels();
            }
            // Batimento do túnel (2002): avisa o aparelho que o túnel subiu.
            var hb = new byte[24];
            Wire.PutHeader(hb, MsgPeerHeartbeat);
            Wire.PutU32(hb, 4, 1);
            Wire.PutU32(hb, 8, Wire.Version);
            Wire.PutU32(hb, 12, 1);
            SendTo(hb, hb.Length, peer);
            Log.Info("P2P: túnel UDP de pé");
            _evUp.Set();
        }

        void TimerLoop()
        {
            while (!_closed)
            {
                Thread.Sleep(20);
                try { _vdt?.Tick(); }
                catch (Exception ex) { Log.Error(ex); }
            }
        }

        // ---------- canais (um por conexão TCP local) ----------

        /// <summary>
        /// Liga uma conexão TCP local à porta <paramref name="remotePort"/> do aparelho (em 127.0.0.1
        /// do lado dele). O socket é fechado quando o canal acaba.
        /// </summary>
        public void OpenChannel(Socket local, ushort remotePort)
        {
            var vdt = _vdt;
            if (vdt == null || !Alive) { try { local.Close(); } catch { } return; }
            Channel ch;
            lock (_gate)
            {
                ushort id = _nextChannel++;
                if (_nextChannel == 0 || _nextChannel == CtrlChannel) _nextChannel = 1;
                ch = new Channel { Id = id, Local = local };
                _channels[id] = ch;
            }
            local.NoDelay = true;
            local.SendTimeout = 5000;
            local.SendBufferSize = 1 << 20;

            // 0xff01: [u16 BE canal][char ip[20]][u16 BE porta]
            var open = new byte[24];
            Wire.PutU16BE(open, 0, ch.Id);
            Wire.PutStr(open, 2, 20, "127.0.0.1");
            Wire.PutU16BE(open, 22, remotePort);
            SendFrame(CtrlChannel, CtrlOpen, open, 0, open.Length);

            var t = new Thread(() => LocalReader(ch)) { IsBackground = true, Name = "P2P canal " + ch.Id };
            t.Start();
        }

        void LocalReader(Channel ch)
        {
            var buf = new byte[16384];
            try
            {
                while (!_closed)
                {
                    int n = ch.Local.Receive(buf);
                    if (n <= 0) break;
                    SendFrame(ch.Id, 0, buf, 0, n);
                }
            }
            catch (Exception) { /* conexão local fechada */ }
            CloseChannel(ch.Id, true);
        }

        void SendFrame(ushort channel, ushort type, byte[] data, int off, int len)
        {
            var vdt = _vdt;
            if (vdt == null) return;
            var f = new byte[FrameHeader + len];
            Wire.PutU16(f, 0, channel);
            Wire.PutU16(f, 2, type);
            Wire.PutU32(f, 4, (uint)len);
            Buffer.BlockCopy(data, off, f, FrameHeader, len);
            vdt.Send(f, 0, f.Length);
        }

        void CloseChannel(ushort id, bool notifyDevice)
        {
            Channel? ch;
            lock (_gate)
            {
                if (!_channels.Remove(id, out ch)) return;
            }
            if (notifyDevice)
            {
                var close = new byte[24];
                Wire.PutU16BE(close, 0, id);
                SendFrame(CtrlChannel, CtrlClose, close, 0, close.Length);
            }
            try { ch.Local.Shutdown(SocketShutdown.Both); } catch { }
            try { ch.Local.Close(); } catch { }
        }

        void CloseChannels()
        {
            List<ushort> ids;
            lock (_gate) ids = new List<ushort>(_channels.Keys);
            foreach (var id in ids) CloseChannel(id, false);
        }

        /// <summary>Dados em ordem vindos do vdt: separa os quadros e entrega a cada canal.</summary>
        void OnStreamData(byte[] d, int off, int len)
        {
            if (_accLen + len > _acc.Length) Array.Resize(ref _acc, Math.Max(_acc.Length * 2, _accLen + len));
            Buffer.BlockCopy(d, off, _acc, _accLen, len);
            _accLen += len;

            int pos = 0;
            while (_accLen - pos >= FrameHeader)
            {
                ushort chId = Wire.U16(_acc, pos);
                ushort type = Wire.U16(_acc, pos + 2);
                uint flen = Wire.U32(_acc, pos + 4);
                if (flen > 4 << 20) { _vdt?.Close(true); _accLen = 0; return; } // fluxo corrompido
                if (_accLen - pos - FrameHeader < flen) break;
                OnFrame(chId, type, _acc, pos + FrameHeader, (int)flen);
                pos += FrameHeader + (int)flen;
            }
            if (pos > 0)
            {
                Buffer.BlockCopy(_acc, pos, _acc, 0, _accLen - pos);
                _accLen -= pos;
            }
        }

        void OnFrame(ushort chId, ushort type, byte[] b, int off, int len)
        {
            if (chId == CtrlChannel)
            {
                if (type == CtrlClose && len >= 2) CloseChannel(Wire.U16BE(b, off), false);
                return;
            }
            Channel? ch;
            lock (_gate) _channels.TryGetValue(chId, out ch);
            if (ch == null) return;
            try
            {
                int sent = 0;
                while (sent < len) sent += ch.Local.Send(b, off + sent, len - sent, SocketFlags.None);
            }
            catch (Exception) { CloseChannel(chId, true); }
        }

        public void Dispose()
        {
            if (_closed) return;
            _vdt?.Close(true);
            _closed = true;
            CloseChannels();
            try { _sock.Close(); } catch { }
        }
    }
}
