using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SecurityWin
{
    /// <summary>
    /// Sobe o túnel P2P da Intelbras (nuvem "Intelbras Cloud") sem o SIM Next, reutilizando a
    /// biblioteca nativa <c>libt2u.dll</c> do SDK. Mapeia uma porta remota do gravador (RTSP 554)
    /// numa porta local (127.0.0.1), encontrando o aparelho pelo ID da nuvem (serial) e furando o NAT.
    ///
    /// O <c>libt2u.dll</c> e o servidor/chaves do cliente Intelbras NÃO ficam no código: são
    /// proprietários do fabricante. A libt2u fica ao lado do exe e os parâmetros do túnel são lidos
    /// de <c>p2p.key</c> ao lado do exe (ver csproj e <c>native/p2p.key.example</c>). Sem esse
    /// arquivo — ou sem a libt2u — o tipo Intelbras P2P fica indisponível. Essas chaves são fixas do
    /// fabricante, não são credenciais do usuário: a senha do DVR continua indo pela URL RTSP.
    /// Nunca registre a chave/senha no log.
    /// </summary>
    internal static class P2pTunnel
    {
        const string RemoteIp = "127.0.0.1"; // o aparelho é achado pelo serial; este arg é só um marcador
        const string KeyFile = "p2p.key";    // servidor e chaves do cliente Intelbras (fora do repositório)
        const string Lib = "libt2u.dll";

        // Carregados de p2p.key em tempo de execução (ver LoadKeys).
        static string _svrAddr = "", _svrKey = "", _channelPasswd = "";
        static ushort _svrPort;

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        static extern void t2u_init(string svraddr, ushort svrport, string svrkey);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern void t2u_set_callback(IntPtr callback);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        static extern int t2u_add_port_v3(string uuid, string passwd, string remote_ip, ushort remote_port, ushort local_port);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern int t2u_port_status(ushort port, ref T2uNetStat st);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern void t2u_del_port(ushort port);

        [StructLayout(LayoutKind.Sequential)]
        struct T2uNetStat
        {
            public IntPtr ip; public int port; public int proxy; public float lost_rate;
            public int bandwidth; public int remote_nattype; public int local_nattype;
            public IntPtr ip6; public int remote_version;
        }
        delegate void ConnCallback(ushort port, int usetime);

        [StructLayout(LayoutKind.Sequential)]
        struct T2uCallback { public IntPtr OnConnect; public IntPtr OnDisconnect; }

        static readonly object Gate = new object();
        static bool _initTried, _initOk;
        static ConnCallback? _onConnect, _onDisconnect; // mantidos vivos enquanto o app roda
        static readonly Dictionary<string, ushort> _ports = new Dictionary<string, ushort>(); // "serial:porta" -> porta local

        /// <summary>true se a libt2u existe e o init foi feito. Sem ela, o tipo P2P não funciona.</summary>
        public static bool Available
        {
            get { lock (Gate) return EnsureInit(); }
        }

        static bool EnsureInit()
        {
            if (_initTried) return _initOk;
            _initTried = true;
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(P2pTunnel).Assembly, (name, asm, path) =>
                {
                    if (string.Equals(name, Lib, StringComparison.OrdinalIgnoreCase))
                    {
                        string p = Path.Combine(AppContext.BaseDirectory, Lib);
                        if (File.Exists(p) && NativeLibrary.TryLoad(p, out var h)) return h;
                    }
                    return IntPtr.Zero;
                });

                if (!LoadKeys())
                {
                    _initOk = false;
                    Log.Info("P2pTunnel: " + KeyFile + " ausente/incompleto; tipo Intelbras P2P indisponível.");
                    return false;
                }

                t2u_init(_svrAddr, _svrPort, _svrKey);
                _onConnect = (p, u) => { };
                _onDisconnect = (p, u) => { };
                var cb = new T2uCallback
                {
                    OnConnect = Marshal.GetFunctionPointerForDelegate(_onConnect),
                    OnDisconnect = Marshal.GetFunctionPointerForDelegate(_onDisconnect),
                };
                IntPtr pcb = Marshal.AllocHGlobal(Marshal.SizeOf(cb));
                Marshal.StructureToPtr(cb, pcb, false);
                t2u_set_callback(pcb);
                _initOk = true;
                Log.Info("P2pTunnel: libt2u iniciado (" + _svrAddr + ")");
            }
            catch (DllNotFoundException)
            {
                _initOk = false;
                Log.Info("P2pTunnel: libt2u.dll não encontrada; tipo Intelbras P2P indisponível.");
            }
            catch (Exception ex)
            {
                _initOk = false;
                Log.Error(ex);
            }
            return _initOk;
        }

        /// <summary>
        /// Lê o servidor e as chaves do cliente Intelbras de <c>p2p.key</c> (ao lado do exe).
        /// Formato: linhas <c>chave=valor</c> (svraddr, svrport, svrkey, passwd); '#' é comentário.
        /// true só se as quatro vierem preenchidas. O arquivo fica fora do repositório.
        /// </summary>
        static bool LoadKeys()
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, KeyFile);
                if (!File.Exists(path)) return false;
                foreach (var raw in File.ReadAllLines(path))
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

        /// <summary>
        /// Garante um túnel para (serial, portaRemota) e devolve a porta local conectada, ou 0 se
        /// não conseguiu (libt2u ausente, aparelho offline, NAT impossível). Reaproveita o túnel
        /// se já estiver de pé; refaz se tiver caído.
        /// </summary>
        public static int EnsurePort(string serial, ushort remotePort)
        {
            serial = (serial ?? "").Trim();
            if (serial.Length == 0) return 0;
            lock (Gate)
            {
                if (!EnsureInit()) return 0;
                string key = serial + ":" + remotePort;
                var stat = new T2uNetStat();
                if (_ports.TryGetValue(key, out ushort existing))
                {
                    if (existing != 0 && t2u_port_status(existing, ref stat) == 1) return existing; // ainda conectado
                    try { if (existing != 0) t2u_del_port(existing); } catch { /* ignore */ }
                    _ports.Remove(key);
                }

                int port;
                try { port = t2u_add_port_v3(serial, _channelPasswd, RemoteIp, remotePort, 0); }
                catch (Exception ex) { Log.Error(ex); return 0; }
                if (port <= 0) return 0;

                int status = 0;
                for (int i = 0; i < 80; i++) // ~8 s
                {
                    status = t2u_port_status((ushort)port, ref stat);
                    if (status == 1 || status < 0) break;
                    Thread.Sleep(100);
                }
                if (status != 1)
                {
                    try { t2u_del_port((ushort)port); } catch { /* ignore */ }
                    return 0;
                }
                _ports[key] = (ushort)port;
                return port;
            }
        }

        /// <summary>Fecha todos os túneis (ao sair do app).</summary>
        public static void CloseAll()
        {
            lock (Gate)
            {
                foreach (var p in _ports.Values)
                {
                    try { if (p != 0) t2u_del_port(p); } catch { /* fechando */ }
                }
                _ports.Clear();
            }
        }
    }
}
