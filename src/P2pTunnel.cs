using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SecurityWin.P2p;

namespace SecurityWin
{
    /// <summary>
    /// Sobe o túnel P2P da Intelbras (nuvem "Intelbras Cloud") sem o SIM Next e sem biblioteca do
    /// fabricante: implementação própria do protocolo (pasta <c>P2p/</c>). Mapeia uma porta remota do
    /// gravador (RTSP 554) numa porta local (127.0.0.1), achando o aparelho pelo ID da nuvem (serial).
    ///
    /// Dois caminhos, nesta ordem:
    /// <list type="number">
    /// <item>Porta UPnP: o servidor informa se o gravador abriu uma porta TCP no roteador. Basta
    ///   conectar nela e mandar <c>CONNECT 127.0.0.1:554</c>; dali em diante é TCP puro.</item>
    /// <item>Túnel UDP: fura o NAT com a ajuda do servidor (<see cref="P2pLink"/>) e leva o TCP
    ///   por cima de um transporte confiável (<see cref="VdtStream"/>).</item>
    /// </list>
    ///
    /// O endereço do servidor e as chaves do cliente Intelbras NÃO ficam no código-fonte: nas Releases
    /// vêm EMBUTIDOS no exe (recurso <c>p2p.key</c>, ver csproj), e em desenvolvimento podem vir de um
    /// <c>p2p.key</c> solto ao lado do exe (ver <c>native/p2p.key.example</c>). Sem nenhum dos dois, o
    /// tipo Intelbras P2P fica indisponível. Embutir só evita um arquivo à mão, não é cifra: quem
    /// desmontar o exe extrai as chaves. Elas são fixas do fabricante, não são credenciais do usuário
    /// (a senha do DVR continua indo pela URL RTSP). Nunca registre a chave/senha no log.
    /// </summary>
    internal static class P2pTunnel
    {
        const string KeyFile = "p2p.key"; // servidor e chaves do cliente Intelbras (fora do repositório)

        // Carregados de p2p.key em tempo de execução (ver LoadKeys).
        static string _svrAddr = "", _svrKey = "", _channelPasswd = "";
        static ushort _svrPort;

        static readonly object Gate = new object();
        static bool _initTried, _initOk;
        static P2pCloud? _cloud;
        static readonly Dictionary<string, PortMap> _ports = new Dictionary<string, PortMap>(); // "serial:porta"

        /// <summary>true se o <c>p2p.key</c> existe e está completo. Sem ele, o tipo P2P não funciona.</summary>
        public static bool Available
        {
            get { lock (Gate) return EnsureInit(); }
        }

        static bool EnsureInit()
        {
            if (_initTried) return _initOk;
            _initTried = true;
            _initOk = LoadKeys();
            if (_initOk) _cloud = new P2pCloud(_svrAddr, _svrPort, _svrKey);
            else Log.Info("P2pTunnel: " + KeyFile + " ausente/incompleto; tipo Intelbras P2P indisponível.");
            return _initOk;
        }

        /// <summary>
        /// Lê o servidor e as chaves do cliente Intelbras. Nas Releases elas vêm EMBUTIDAS no exe
        /// (recurso <c>p2p.key</c>, ver csproj); em desenvolvimento, se não houver recurso, cai para
        /// um <c>p2p.key</c> solto ao lado do exe. Formato: linhas <c>chave=valor</c> (svraddr,
        /// svrport, svrkey, passwd); '#' é comentário. true só se as quatro vierem preenchidas.
        /// </summary>
        static bool LoadKeys()
        {
            try
            {
                string[]? lines = ReadEmbeddedKey() ?? ReadLooseKey();
                if (lines == null) return false;
                foreach (var raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "svraddr": _svrAddr = v; break;
                        case "svrport": ushort.TryParse(v, out _svrPort); break;
                        case "svrkey": _svrKey = v; break;
                        case "passwd": _channelPasswd = v; break;
                    }
                }
                return _svrAddr.Length > 0 && _svrPort != 0 && _svrKey.Length > 0 && _channelPasswd.Length > 0;
            }
            catch (Exception ex) { Log.Error(ex); return false; }
        }

        /// <summary>Recurso embutido no exe (nome lógico "p2p.key"); null se não foi embutido (dev sem chaves).</summary>
        static string[]? ReadEmbeddedKey()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(KeyFile);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            string? l;
            while ((l = reader.ReadLine()) != null) lines.Add(l);
            return lines.ToArray();
        }

        /// <summary>Alternativa de desenvolvimento: <c>p2p.key</c> solto ao lado do exe. null se não existe.</summary>
        static string[]? ReadLooseKey()
        {
            string path = Path.Combine(AppContext.BaseDirectory, KeyFile);
            return File.Exists(path) ? File.ReadAllLines(path) : null;
        }

        /// <summary>
        /// Garante um túnel para (serial, portaRemota) e devolve a porta local, ou 0 se não
        /// conseguiu (sem p2p.key, aparelho offline, NAT impossível). Reaproveita o túnel se ainda
        /// estiver de pé; refaz se tiver caído. Pode levar alguns segundos: não chame na thread da
        /// interface.
        /// </summary>
        public static int EnsurePort(string serial, ushort remotePort)
        {
            serial = (serial ?? "").Trim();
            if (serial.Length == 0) return 0;
            lock (Gate)
            {
                if (!EnsureInit() || _cloud == null) return 0;
                string key = serial.ToUpperInvariant() + ":" + remotePort;
                if (_ports.TryGetValue(key, out var existing))
                {
                    if (existing.Healthy) return existing.LocalPort;
                    existing.Dispose();
                    _ports.Remove(key);
                }
                try
                {
                    var map = PortMap.Create(_cloud, serial, remotePort, _channelPasswd);
                    if (map == null) return 0;
                    _ports[key] = map;
                    return map.LocalPort;
                }
                catch (Exception ex) { Log.Error(ex); return 0; }
            }
        }

        /// <summary>Fecha todos os túneis (ao sair do app).</summary>
        public static void CloseAll()
        {
            lock (Gate)
            {
                foreach (var p in _ports.Values)
                {
                    try { p.Dispose(); } catch { /* fechando */ }
                }
                _ports.Clear();
            }
        }

        /// <summary>
        /// Uma porta local (127.0.0.1) que leva cada conexão aceita até a porta remota do aparelho,
        /// pela porta UPnP ou pelo túnel UDP.
        /// </summary>
        sealed class PortMap : IDisposable
        {
            readonly TcpListener _listener;
            readonly ushort _remotePort;
            readonly IPEndPoint? _upnp;
            readonly P2pLink? _link;
            volatile bool _failed, _closed;

            public int LocalPort { get; }
            public bool Healthy => !_closed && !_failed && (_link == null || _link.Alive);

            PortMap(ushort remotePort, IPEndPoint? upnp, P2pLink? link)
            {
                _remotePort = remotePort;
                _upnp = upnp;
                _link = link;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                var t = new Thread(AcceptLoop) { IsBackground = true, Name = "P2P porta " + LocalPort };
                t.Start();
            }

            public static PortMap? Create(P2pCloud cloud, string serial, ushort remotePort, string passwd)
            {
                if (!cloud.EnsureReady()) return null;

                // 1) Porta UPnP do gravador: testa uma conexão antes de usar.
                var upnp = cloud.QueryUpnp(serial);
                if (upnp != null)
                {
                    var test = ConnectUpnp(upnp, remotePort);
                    if (test != null)
                    {
                        test.Close();
                        Log.Info("P2P: usando a porta UPnP do gravador");
                        return new PortMap(remotePort, upnp, null);
                    }
                    Log.Info("P2P: porta UPnP não respondeu; tentando o túnel UDP");
                }

                // 2) Túnel UDP (NAT furado)
                var link = P2pLink.Open(cloud, serial, passwd);
                return link == null ? null : new PortMap(remotePort, null, link);
            }

            /// <summary>Conecta na porta UPnP e pede o encaminhamento (CONNECT); null se falhar.</summary>
            static Socket? ConnectUpnp(IPEndPoint ep, ushort remotePort)
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    s.NoDelay = true;
                    var ar = s.BeginConnect(ep, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) throw new TimeoutException();
                    s.EndConnect(ar);
                    string req = "CONNECT 127.0.0.1:" + remotePort + " HTTP/1.1\r\nHost: 127.0.0.1:" + remotePort
                               + "\r\nT2uClient: " + Wire.Version + "\r\nContent-Length: 0\r\n\r\n";
                    s.Send(Encoding.ASCII.GetBytes(req));

                    // Lê a resposta byte a byte até a linha em branco, para não engolir dados do RTSP.
                    s.ReceiveTimeout = 5000;
                    var sb = new StringBuilder();
                    var one = new byte[1];
                    while (sb.Length < 1024 && !sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (s.Receive(one) <= 0) throw new IOException("fechada");
                        sb.Append((char)one[0]);
                    }
                    string status = sb.ToString();
                    int sp = status.IndexOf(' ');
                    if (sp < 0 || !status.Substring(sp + 1).StartsWith("200", StringComparison.Ordinal)) throw new IOException("recusado");
                    s.ReceiveTimeout = 0;
                    return s;
                }
                catch (Exception)
                {
                    try { s.Close(); } catch { }
                    return null;
                }
            }

            void AcceptLoop()
            {
                while (!_closed)
                {
                    Socket client;
                    try { client = _listener.AcceptSocket(); }
                    catch (Exception) { return; }
                    if (_link != null)
                    {
                        _link.OpenChannel(client, _remotePort);
                        continue;
                    }
                    Task.Run(() =>
                    {
                        var remote = ConnectUpnp(_upnp!, _remotePort);
                        if (remote == null)
                        {
                            _failed = true; // o próximo EnsurePort refaz (porta UPnP mudou, gravador reiniciou…)
                            try { client.Close(); } catch { }
                            return;
                        }
                        client.NoDelay = true;
                        Bridge(client, remote);
                    });
                }
            }

            /// <summary>Copia nos dois sentidos até um lado fechar.</summary>
            static void Bridge(Socket a, Socket b)
            {
                var sa = new NetworkStream(a, true);
                var sb = new NetworkStream(b, true);
                Task t1 = sa.CopyToAsync(sb), t2 = sb.CopyToAsync(sa);
                Task.WhenAny(t1, t2).ContinueWith(_ =>
                {
                    try { sa.Dispose(); } catch { }
                    try { sb.Dispose(); } catch { }
                });
            }

            public void Dispose()
            {
                _closed = true;
                try { _listener.Stop(); } catch { }
                _link?.Dispose();
            }
        }
    }
}
