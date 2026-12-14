using System;
using System.Collections.Generic;

namespace SecurityWin.P2p
{
    /// <summary>
    /// Transporte confiável sobre UDP usado depois que o túnel P2P sobe ("vdt"). Cada pacote começa
    /// com <c>12 01 10 tipo</c>; os números vão em ordem de rede (big-endian).
    ///
    /// <list type="bullet">
    /// <item>0 batimento: seg, useg, contador, vagas totais, vagas livres (20 bytes); o outro lado devolve como 1.</item>
    /// <item>2 dados: seq, tamanho, fim-de-bloco, nº de reenvios, janela, 3 bytes zero, dados (até 1384).</item>
    /// <item>3 confirmação: vagas livres, nº de faltas, maior seq recebido, 0, lista de seqs faltando.</item>
    /// <item>4 sonda: último seq enviado (o outro lado responde com uma confirmação).</item>
    /// <item>5/6 teste de MTU e resposta (16 bytes ecoados); 7 encerramento.</item>
    /// </list>
    ///
    /// Quem recebe confirma quando chegaram "janela" pacotes desde a última confirmação. Tudo que
    /// estiver até o maior seq e fora da lista de faltas conta como entregue.
    /// </summary>
    internal sealed class VdtStream
    {
        const byte TypeHeartbeat = 0, TypeHeartbeatReply = 1, TypeData = 2, TypeAck = 3, TypeProbe = 4,
                   TypeMtu = 5, TypeMtuReply = 6, TypeClose = 7;
        const int HeaderSize = 16;
        const int MaxPayload = 1024;   // nossos envios são pequenos (comandos RTSP)
        const ushort RecvSlots = 357;  // vagas anunciadas (mesmo valor do cliente original)
        const int MaxNacks = 340;      // cabe num pacote de 1400 bytes
        const int MaxBuffered = 4096;  // pacotes fora de ordem guardados no máximo
        const int DeadAfterMs = 10000; // sem nada do outro lado por 10 s = túnel caiu

        sealed class TxPacket
        {
            public uint Seq;
            public byte[] Data = Array.Empty<byte>(); // pacote inteiro, com cabeçalho
            public long SentAt;
            public bool Nacked;
            public int Retries;
        }

        readonly Action<byte[], int> _send;
        readonly Action<byte[], int, int> _deliver;
        readonly object _gate = new object();

        // envio
        uint _txSeq;
        readonly List<TxPacket> _inflight = new List<TxPacket>();
        readonly Queue<(byte[] buf, bool last)> _txQueue = new Queue<(byte[], bool)>();
        int _peerWindow = 32;
        int _rttMs = 200;

        // recepção
        uint _delivered, _maxSeen, _lastAckMax, _probeSeq;
        readonly SortedDictionary<uint, byte[]> _rxBuf = new SortedDictionary<uint, byte[]>();
        int _rxSinceAck;
        bool _ackPending;
        long _lastAckSent;

        // batimento
        uint _hbCounter;
        long _lastHbSent, _lastHbReply, _lastRecv;

        public bool Closed { get; private set; }
        public event Action? OnClosed;

        /// <param name="send">Manda um datagrama ao aparelho.</param>
        /// <param name="deliver">Recebe os dados já em ordem (chamado na thread de recepção).</param>
        public VdtStream(Action<byte[], int> send, Action<byte[], int, int> deliver)
        {
            _send = send;
            _deliver = deliver;
            _lastRecv = Environment.TickCount64;
        }

        static bool IsVdt(byte[] b, int n) => n >= 4 && b[0] == 0x12 && b[1] == 0x01 && b[2] == 0x10;
        public static bool Matches(byte[] b, int n) => IsVdt(b, n);

        static byte[] NewPacket(byte type, int size)
        {
            var p = new byte[size];
            p[0] = 0x12; p[1] = 0x01; p[2] = 0x10; p[3] = type;
            return p;
        }

        /// <summary>Envia dados (divididos em pacotes de até <see cref="MaxPayload"/>).</summary>
        public void Send(byte[] data, int off, int len)
        {
            lock (_gate)
            {
                if (Closed) return;
                while (len > 0)
                {
                    int n = Math.Min(len, MaxPayload);
                    var chunk = new byte[n];
                    Buffer.BlockCopy(data, off, chunk, 0, n);
                    off += n; len -= n;
                    _txQueue.Enqueue((chunk, len == 0));
                }
                Pump();
            }
        }

        /// <summary>Manda o que couber na janela. Chamar com o lock.</summary>
        void Pump()
        {
            long now = Environment.TickCount64;
            while (_txQueue.Count > 0 && _inflight.Count < _peerWindow)
            {
                var (chunk, last) = _txQueue.Dequeue();
                var p = NewPacket(TypeData, HeaderSize + chunk.Length);
                uint seq = ++_txSeq;
                Wire.PutU32BE(p, 4, seq);
                Wire.PutU16BE(p, 8, (ushort)chunk.Length);
                p[10] = (byte)(last ? 1 : 0);
                p[11] = 0;                                  // nº de reenvios
                p[12] = (byte)(_txQueue.Count == 0 ? 1 : 5); // janela: 1 = confirme já
                Buffer.BlockCopy(chunk, 0, p, HeaderSize, chunk.Length);
                _inflight.Add(new TxPacket { Seq = seq, Data = p, SentAt = now });
                _send(p, p.Length);
            }
        }

        /// <summary>Trata um datagrama vdt vindo do aparelho.</summary>
        public void OnPacket(byte[] b, int n)
        {
            if (!IsVdt(b, n)) return;
            List<byte[]>? ready = null;
            bool closeNow = false;
            lock (_gate)
            {
                if (Closed) return;
                long now = Environment.TickCount64;
                _lastRecv = now;
                switch (b[3])
                {
                    case TypeHeartbeat when n >= 20:
                    {
                        // Devolve o mesmo pacote como resposta; as vagas do outro lado limitam nossa janela.
                        int slots = Wire.U16BE(b, 16);
                        if (slots > 0) _peerWindow = Math.Clamp(slots, 1, 32);
                        var r = new byte[20];
                        Buffer.BlockCopy(b, 0, r, 0, 20);
                        r[3] = TypeHeartbeatReply;
                        _send(r, r.Length);
                        break;
                    }
                    case TypeHeartbeatReply when n >= 20:
                        if (Wire.U32BE(b, 12) == _hbCounter) _hbCounter++;
                        if (_lastHbSent > 0) _rttMs = (_rttMs + (int)Math.Clamp(now - _lastHbSent, 1, 3000)) / 2;
                        _lastHbReply = now;
                        break;
                    case TypeData when n >= HeaderSize:
                        ready = OnData(b, n);
                        break;
                    case TypeAck when n >= HeaderSize:
                        OnAck(b, n);
                        break;
                    case TypeProbe when n >= 8:
                        _probeSeq = Wire.U32BE(b, 4);
                        SendAck();
                        break;
                    case TypeMtu when n >= 16:
                    {
                        var r = new byte[16];
                        Buffer.BlockCopy(b, 0, r, 0, 16);
                        r[3] = TypeMtuReply;
                        _send(r, r.Length);
                        break;
                    }
                    case TypeClose:
                        closeNow = true;
                        break;
                }
            }
            if (ready != null)
                foreach (var d in ready) _deliver(d, 0, d.Length);
            if (closeNow) Close(false);
        }

        List<byte[]>? OnData(byte[] b, int n)
        {
            uint seq = Wire.U32BE(b, 4);
            int len = Wire.U16BE(b, 8);
            if (HeaderSize + len > n) return null;
            if (seq > _delivered && !_rxBuf.ContainsKey(seq) && _rxBuf.Count < MaxBuffered)
            {
                var d = new byte[len];
                Buffer.BlockCopy(b, HeaderSize, d, 0, len);
                _rxBuf[seq] = d;
                if (seq > _maxSeen) _maxSeen = seq;
            }
            List<byte[]>? ready = null;
            while (_rxBuf.Remove(_delivered + 1, out var next))
            {
                _delivered++;
                (ready ??= new List<byte[]>()).Add(next);
            }

            // Confirma quando juntou "janela" pacotes (ou saltou uma janela de seqs).
            _rxSinceAck++;
            int window = Math.Max((int)b[12], 1);
            if (_rxSinceAck >= window || (seq > _lastAckMax && seq - _lastAckMax >= window)) SendAck();
            else if (_rxBuf.Count > 0) _ackPending = true;
            return ready;
        }

        /// <summary>Confirmação com a lista do que falta (até o maior seq visto ou o da sonda).</summary>
        void SendAck()
        {
            var nacks = new List<uint>();
            uint ackSeq = _maxSeen;
            uint top = Math.Max(_maxSeen, _probeSeq);
            for (uint s = _delivered + 1; s <= top && s != 0; s++)
            {
                if (_rxBuf.ContainsKey(s)) continue;
                if (nacks.Count == MaxNacks)
                {
                    if (s <= _maxSeen) ackSeq = s - 1;
                    break;
                }
                nacks.Add(s);
            }
            var p = NewPacket(TypeAck, HeaderSize + 4 * nacks.Count);
            Wire.PutU16BE(p, 4, (ushort)Math.Max(0, RecvSlots - _rxBuf.Count));
            Wire.PutU16BE(p, 6, (ushort)nacks.Count);
            Wire.PutU32BE(p, 8, ackSeq);
            for (int i = 0; i < nacks.Count; i++) Wire.PutU32BE(p, HeaderSize + 4 * i, nacks[i]);
            _send(p, p.Length);
            _rxSinceAck = 0;
            _lastAckMax = _maxSeen;
            _probeSeq = 0;
            _ackPending = false;
            _lastAckSent = Environment.TickCount64;
        }

        void OnAck(byte[] b, int n)
        {
            int count = Math.Min((int)Wire.U16BE(b, 6), (n - HeaderSize) / 4);
            uint ackSeq = Wire.U32BE(b, 8);
            var missing = new HashSet<uint>();
            for (int i = 0; i < count; i++) missing.Add(Wire.U32BE(b, HeaderSize + 4 * i));
            _inflight.RemoveAll(p =>
            {
                if (missing.Contains(p.Seq)) { p.Nacked = true; return false; }
                return p.Seq <= ackSeq;
            });
            Pump();
        }

        /// <summary>Relógio do transporte (chamar a cada ~20 ms): reenvios, confirmações e batimento.</summary>
        public void Tick()
        {
            bool dead = false;
            lock (_gate)
            {
                if (Closed) return;
                long now = Environment.TickCount64;

                // Reenvia o que foi dado como perdido, ou o que ficou sem confirmação tempo demais.
                int rto = Math.Max(4 * _rttMs, 400);
                foreach (var p in _inflight)
                {
                    long age = now - p.SentAt;
                    if ((p.Nacked && age >= _rttMs + 50) || age >= rto)
                    {
                        if (++p.Retries > 40) { dead = true; break; }
                        p.Data[11] = (byte)Math.Min(p.Retries, 255);
                        p.Data[12] = 1; // pede confirmação imediata
                        p.SentAt = now;
                        p.Nacked = false;
                        _send(p.Data, p.Data.Length);
                    }
                }

                // Buracos na recepção: lembra o outro lado do que falta.
                if (_ackPending && now - _lastAckSent >= 50) SendAck();

                // Batimento a cada ~5 s (ou mais rápido se a resposta não vier).
                if (now - _lastHbReply >= 5000 && now - _lastHbSent >= Math.Max(_rttMs + 100, 1000))
                {
                    var hb = NewPacket(TypeHeartbeat, 20);
                    Wire.PutU32BE(hb, 4, Wire.Now());
                    Wire.PutU32BE(hb, 8, Wire.Usec());
                    Wire.PutU32BE(hb, 12, _hbCounter);
                    Wire.PutU16BE(hb, 16, RecvSlots);
                    Wire.PutU16BE(hb, 18, (ushort)Math.Max(0, RecvSlots - _rxBuf.Count));
                    _lastHbSent = now;
                    _send(hb, hb.Length);
                }

                if (now - _lastRecv > DeadAfterMs) dead = true;
            }
            if (dead) Close(true);
        }

        /// <summary>Encerra o transporte; <paramref name="notify"/> avisa o aparelho.</summary>
        public void Close(bool notify)
        {
            lock (_gate)
            {
                if (Closed) return;
                Closed = true;
                if (notify)
                {
                    var p = NewPacket(TypeClose, 12);
                    Wire.PutU32BE(p, 4, Wire.Now());
                    Wire.PutU32BE(p, 8, Wire.Usec());
                    _send(p, p.Length);
                    _send(p, p.Length);
                }
            }
            OnClosed?.Invoke();
        }
    }
}
