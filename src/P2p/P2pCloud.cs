using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SecurityWin.P2p
{
    /// <summary>
    /// Conversa com os servidores P2P da Intelbras (protocolo "vvnat"): acha a lista de servidores,
    /// escolhe o que responde primeiro, registra este cliente (para o servidor poder repassar a
    /// resposta do aparelho) e mantém o registro vivo. Também consulta a porta UPnP do aparelho e
    /// envia o pedido de conexão (1004) usado para furar o NAT.
    ///
    /// Todas as mensagens começam com 0x2012 + id (little-endian). As partes cifradas usam TEA com o
    /// próprio cabeçalho como chave (ver <see cref="Tea"/>). Nunca registre a chave do servidor.
    /// </summary>
    internal sealed class P2pCloud : IDisposable
    {
        // Ids das mensagens trocadas com o servidor
        public const ushort MsgServerList = 5001, MsgServerListReply = 5002;
        public const ushort MsgProbe = 1000, MsgProbeReply = 1001;
        public const ushort MsgRegister = 1012, MsgRegisterReply = 1013;
        public const ushort MsgConnect = 1004, MsgConnectReply = 1005;
        public const ushort MsgUpnpQuery = 1101, MsgUpnpReply = 1102;

        /// <summary>Tipo de NAT anunciado (4 = "port restricted", o caso comum dos roteadores domésticos).</summary>
        public const uint NatType = 4;
        const uint Platform = 3; // Windows, como o cliente original

        readonly string _svrAddr, _svrKey;
        readonly ushort _svrPort;
        readonly Socket _sock;
        readonly Thread _rx;
        readonly object _gate = new object();
        readonly AutoResetEvent _evList = new AutoResetEvent(false), _evProbe = new AutoResetEvent(false), _evReg = new AutoResetEvent(false);
        readonly ConcurrentDictionary<uint, Action<byte[]>> _pending = new ConcurrentDictionary<uint, Action<byte[]>>();
        readonly Timer _heartbeat;

        List<IPEndPoint> _servers = new List<IPEndPoint>();
        volatile IPEndPoint? _best;
        volatile string _publicIp = "";
        long _lastRegReplyTicks;
        int _regInterval = 25; // segundos (o servidor informa na resposta do registro)
        volatile bool _closed;

        /// <summary>Identificador deste cliente na nuvem (aleatório por execução).</summary>
        public string Uuid { get; } = Wire.NewUuid();
        /// <summary>Servidor escolhido (o que respondeu primeiro).</summary>
        public IPEndPoint? Server => _best;
        /// <summary>IP público deste computador, como o servidor o vê.</summary>
        public string PublicIp => _publicIp;

        public P2pCloud(string svrAddr, ushort svrPort, string svrKey)
        {
            _svrAddr = svrAddr;
            _svrPort = svrPort;
            _svrKey = svrKey;
            _sock = NewUdpSocket();
            _rx = new Thread(ReceiveLoop) { IsBackground = true, Name = "P2P nuvem" };
            _rx.Start();
            _heartbeat = new Timer(_ => SendRegister(), null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>Socket UDP IPv4 numa porta livre, sem o erro 10054 do Windows (ICMP "porta inacessível").</summary>
        public static Socket NewUdpSocket()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            const int SIO_UDP_CONNRESET = -1744830452;
            try { s.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { /* não é Windows */ }
            s.ReceiveBufferSize = 1 << 20;
            s.Bind(new IPEndPoint(IPAddress.Any, 0));
            return s;
        }

        /// <summary>
        /// Garante servidor escolhido e registro em dia. Na primeira vez (ou se o registro caiu)
        /// refaz tudo: lista de servidores, escolha e registro. Pode levar alguns segundos.
        /// </summary>
        public bool EnsureReady()
        {
            lock (_gate)
            {
                if (_closed) return false;
                long age = Environment.TickCount64 - Interlocked.Read(ref _lastRegReplyTicks);
                if (_best != null && age < (_regInterval * 3 + 5) * 1000L) return true;
                try { return Discover(); }
                catch (Exception ex) { Log.Error(ex); return false; }
            }
        }

        bool Discover()
        {
            IPAddress[] addrs;
            try { addrs = Dns.GetHostAddresses(_svrAddr); }
            catch (Exception ex) { Log.Info("P2P: servidor não resolvido (" + ex.Message + ")"); return false; }
            var v4 = new List<IPAddress>();
            foreach (var a in addrs) if (a.AddressFamily == AddressFamily.InterNetwork) v4.Add(a);
            if (v4.Count == 0) { Log.Info("P2P: servidor sem endereço IPv4"); return false; }
            _evList.Reset(); _evProbe.Reset(); _evReg.Reset(); // respostas de uma tentativa anterior não contam

            // 1) Lista de servidores (5001 -> 5002)
            lock (_servers) _servers = new List<IPEndPoint>();
            for (int i = 0; i < 3 && ServerCount() == 0; i++)
            {
                var req = new byte[16];
                Wire.PutHeader(req, MsgServerList);
                Wire.PutU32(req, 4, Wire.Now());
                Wire.PutU32(req, 8, 0x00320001); // campos fixos do cliente original (01 00 32 00 01 00 00 00)
                Wire.PutU32(req, 12, 1);
                foreach (var a in v4) SendTo(req, req.Length, new IPEndPoint(a, _svrPort));
                _evList.WaitOne(1500);
            }
            if (ServerCount() == 0)
            {
                // Sem a lista: os mesmos IPs atendem na porta seguinte (1250 -> 1251).
                lock (_servers) foreach (var a in v4) _servers.Add(new IPEndPoint(a, _svrPort + 1));
            }

            // 2) Escolhe o servidor que responde primeiro (1000 -> 1001); a resposta traz nosso IP público.
            _best = null;
            List<IPEndPoint> list;
            lock (_servers) list = new List<IPEndPoint>(_servers);
            for (int i = 0; i < 3 && _best == null; i++)
            {
                var probe = new byte[12];
                Wire.PutHeader(probe, MsgProbe);
                Wire.PutU32(probe, 4, Wire.Now());
                Wire.PutU32(probe, 8, (Wire.Random32() & 0xffff) | 0x00080000);
                foreach (var ep in list) SendTo(probe, probe.Length, ep);
                _evProbe.WaitOne(1500);
            }
            if (_best == null) { Log.Info("P2P: nenhum servidor respondeu"); return false; }

            // 3) Registro (1012 -> 1013) e batimento periódico
            Interlocked.Exchange(ref _lastRegReplyTicks, 0);
            for (int i = 0; i < 3; i++)
            {
                SendRegister();
                if (_evReg.WaitOne(1500)) break;
            }
            if (Interlocked.Read(ref _lastRegReplyTicks) == 0) { Log.Info("P2P: registro no servidor sem resposta"); return false; }
            _heartbeat.Change(_regInterval * 1000, _regInterval * 1000);
            Log.Info("P2P: registrado no servidor (" + list.Count + " servidores na lista)");
            return true;
        }

        int ServerCount() { lock (_servers) return _servers.Count; }

        /// <summary>Registro/batimento (1012): chave do servidor cifrada + nosso uuid + versão e NAT.</summary>
        void SendRegister()
        {
            var best = _best;
            if (best == null || _closed) return;
            var p = new byte[160];
            Wire.PutHeader(p, MsgRegister);
            Wire.PutU32(p, 4, Wire.Now());
            Wire.PutU32(p, 8, Wire.Random32());
            Wire.PutU32(p, 12, Wire.Random32());
            Wire.PutStr(p, 0x10, 32, _svrKey);
            Tea.Encrypt(p, 0x10, 32, p, 0);
            Wire.PutStr(p, 0x30, 100, Uuid);
            Wire.PutU32(p, 0x94, Wire.Version);
            Wire.PutU32(p, 0x98, NatType);
            Wire.PutU32(p, 0x9c, Platform);
            SendTo(p, p.Length, best);
        }

        void SendTo(byte[] buf, int len, IPEndPoint ep)
        {
            try { _sock.SendTo(buf, 0, len, SocketFlags.None, ep); }
            catch (Exception) { /* rede fora: a próxima tentativa resolve */ }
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

        void Handle(byte[] b, int n, IPEndPoint from)
        {
            switch (Wire.MsgId(b, n))
            {
                case MsgServerListReply when n > 20:
                {
                    // 20 bytes de cabeçalho; depois o texto cifrado "ip:porta|dominio|ipv6\n..."
                    int len = (int)Math.Min(Wire.U32(b, 16), (uint)(n - 20));
                    int clen = (n - 20) & ~7;
                    var data = new byte[clen];
                    Buffer.BlockCopy(b, 20, data, 0, clen);
                    Tea.Decrypt(data, 0, clen, b, 0);
                    string text = Wire.Str(data, 0, Math.Min(len, clen));
                    var list = new List<IPEndPoint>();
                    foreach (var line in text.Split('\n'))
                    {
                        string ipPort = line.Split('|')[0].Trim();
                        int colon = ipPort.LastIndexOf(':');
                        if (colon > 0 && IPAddress.TryParse(ipPort.Substring(0, colon), out var ip)
                            && ip.AddressFamily == AddressFamily.InterNetwork
                            && ushort.TryParse(ipPort.Substring(colon + 1), out ushort port) && port != 0)
                            list.Add(new IPEndPoint(ip, port));
                    }
                    if (list.Count > 0)
                    {
                        lock (_servers) if (_servers.Count == 0) _servers = list;
                        _evList.Set();
                    }
                    break;
                }
                case MsgProbeReply when n >= 22:
                    if (_best == null)
                    {
                        _publicIp = Wire.Str(b, 4, 16);
                        _best = from;
                        _evProbe.Set();
                    }
                    break;
                case MsgRegisterReply when n >= 12:
                {
                    uint interval = Wire.U32(b, 8);
                    if (interval >= 5 && interval <= 600) _regInterval = (int)interval;
                    Interlocked.Exchange(ref _lastRegReplyTicks, Environment.TickCount64);
                    _evReg.Set();
                    break;
                }
                case MsgConnect when n >= 0x24c:
                {
                    // Pedido de conexão do aparelho, repassado pelo servidor: casa com o nosso pelo msgid.
                    uint ours = Wire.U32(b, 0x148);
                    if (_pending.TryGetValue(ours, out var cb))
                    {
                        var copy = new byte[n];
                        Buffer.BlockCopy(b, 0, copy, 0, n);
                        cb(copy);
                    }
                    break;
                }
            }
        }

        /// <summary>Recebe o pedido de conexão (1004) que o aparelho manda em resposta ao nosso msgid.</summary>
        public void AddPending(uint msgId, Action<byte[]> onDevice) => _pending[msgId] = onDevice;
        public void RemovePending(uint msgId) => _pending.TryRemove(msgId, out _);

        /// <summary>
        /// Monta o pedido de conexão (1004) para o aparelho <paramref name="serial"/>. Vai pelo socket
        /// do túnel (o servidor anota o endereço público dele e repassa ao aparelho).
        /// </summary>
        public byte[] BuildConnect(uint msgId, string serial, ushort localPort, string passwd)
        {
            var p = new byte[0x24c];
            Wire.PutHeader(p, MsgConnect);
            Wire.PutU32(p, 4, msgId);
            Wire.PutStr(p, 0x08, 100, Uuid);
            Wire.PutStr(p, 0x6c, 100, serial);
            Wire.PutU16(p, 0xe2, localPort);
            Wire.PutStr(p, 0xe4, 100, LocalIp());
            Wire.PutU32(p, 0x160, Wire.Now());
            Wire.PutU32(p, 0x164, Wire.Version);
            Wire.PutU32(p, 0x168, NatType);
            Wire.PutStr(p, 0x16c, 100, _publicIp.Length > 0 ? _publicIp + "," : "");
            Wire.PutStr(p, 0x1d4, 36, Wire.Md5Hex(passwd));
            return p;
        }

        /// <summary>IP desta máquina na rede local (o da interface que sai para o servidor).</summary>
        string LocalIp()
        {
            try
            {
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(_best ?? new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53));
                return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
            }
            catch { return "0.0.0.0"; }
        }

        /// <summary>
        /// Pergunta ao servidor se o aparelho tem uma porta UPnP aberta no roteador (1101 -> 1102).
        /// Devolve o endereço público dela, ou null.
        /// </summary>
        public IPEndPoint? QueryUpnp(string serial)
        {
            var best = _best;
            if (best == null) return null;
            using var s = NewUdpSocket();
            s.ReceiveTimeout = 1500;
            byte[] plain = Encoding.ASCII.GetBytes(serial + "\0");
            int clen = (plain.Length + 7) & ~7;
            var p = new byte[20 + clen];
            Wire.PutHeader(p, MsgUpnpQuery);
            Wire.PutU32(p, 4, Wire.Now());
            Wire.PutU32(p, 8, Wire.Usec());
            Wire.PutU16(p, 16, (ushort)plain.Length);
            Wire.PutU16(p, 18, (ushort)clen);
            Buffer.BlockCopy(plain, 0, p, 20, plain.Length);
            Tea.Encrypt(p, 20, clen, p, 0);

            var buf = new byte[2048];
            for (int i = 0; i < 3; i++)
            {
                try { s.SendTo(p, best); } catch (SocketException) { return null; }
                long until = Environment.TickCount64 + 1500;
                while (Environment.TickCount64 < until)
                {
                    int n;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    try { n = s.ReceiveFrom(buf, ref from); }
                    catch (SocketException) { break; }
                    if (Wire.MsgId(buf, n) != MsgUpnpReply || n < 20) continue;
                    int plen = Wire.U16(buf, 16), rlen = Math.Min(Wire.U16(buf, 18), n - 20) & ~7;
                    Tea.Decrypt(buf, 20, rlen, buf, 0);
                    // "serial|estado|ip|porta"
                    var f = Wire.Str(buf, 20, Math.Min(plen, rlen)).Split('|');
                    if (f.Length >= 4 && string.Equals(f[0], serial, StringComparison.OrdinalIgnoreCase) && f[1] == "1"
                        && IPAddress.TryParse(f[2], out var ip) && ushort.TryParse(f[3], out ushort port) && port != 0)
                        return new IPEndPoint(ip, port);
                    return null;
                }
            }
            return null;
        }

        public void Dispose()
        {
            _closed = true;
            _heartbeat.Dispose();
            try { _sock.Close(); } catch { /* fechando */ }
        }
    }
}
