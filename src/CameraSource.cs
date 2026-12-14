using System;
using System.Text.RegularExpressions;

namespace SecurityWin
{
    /// <summary>
    /// Endereço de um fluxo pronto para o LibVLC. <see cref="Mrl"/> tem usuário e senha embutidos:
    /// nunca grave no log; use <see cref="Safe"/> (sem credenciais) para mostrar ou registrar.
    /// </summary>
    internal sealed record StreamAddress(string Mrl, string User, string Password, string Safe, string Host, string[]? Options = null, string? Unavailable = null);

    /// <summary>Monta os endereços RTSP de cada tipo de câmera e os textos de exibição.</summary>
    internal static class CameraSource
    {
        /// <summary>
        /// high = qualidade alta (tela grande); senão a baixa (mosaico).
        /// Tapo: /stream1 e /stream2. Intelbras (base Dahua): /cam/realmonitor?channel=N&amp;subtype=0|1.
        /// </summary>
        public static StreamAddress Get(Camera c, bool high)
        {
            string user = c.User.Trim();
            string pass = c.Password;
            switch (c.Kind)
            {
                case "tapo":
                {
                    string host = CleanHost(c.Host);
                    string path = high ? "/stream1" : "/stream2";
                    return Build(host, c.Port, path, user, pass);
                }
                case "intelbras":
                {
                    string host = CleanHost(c.Host);
                    string path = $"/cam/realmonitor?channel={c.Channel}&subtype={(high ? 0 : 1)}";
                    return Build(host, c.Port, path, user, pass);
                }
                case "p2p":
                {
                    // Gravador Intelbras alcançado pela nuvem (P2P), sem o SIM Next: o SecurityWin sobe o
                    // túnel sozinho (implementação própria em P2p/) e mapeia o RTSP do DVR numa porta local.
                    // O aparelho é achado pelo ID da nuvem (serial), guardado em Host.
                    string serial = (c.Host ?? "").Trim();
                    int port = P2pTunnel.EnsurePort(serial, 554);
                    string path = $"/cam/realmonitor?channel={c.Channel}&subtype={(high ? 0 : 1)}";
                    if (port == 0)
                    {
                        string why = P2pTunnel.Available
                            ? "Conectando ao gravador pela nuvem (P2P)…"
                            : "Recurso P2P indisponível (arquivo p2p.key ausente).";
                        return new StreamAddress("", user, pass, "Intelbras P2P · canal " + c.Channel, "127.0.0.1", Unavailable: why);
                    }
                    return Build("127.0.0.1", port, path, user, pass);
                }
                default:
                {
                    string url = (high || string.IsNullOrWhiteSpace(c.SubUrl) ? c.MainUrl : c.SubUrl).Trim();
                    return FromUrl(url, user, pass);
                }
            }
        }

        static StreamAddress Build(string host, int port, string path, string user, string pass)
        {
            string hostPort = (host.Contains(':') && !host.StartsWith("[") ? "[" + host + "]" : host) + ":" + port;
            string safe = "rtsp://" + hostPort + path;
            string mrl = user.Length > 0
                ? "rtsp://" + Uri.EscapeDataString(user) + ":" + Uri.EscapeDataString(pass) + "@" + hostPort + path
                : safe;
            return new StreamAddress(mrl, user, pass, safe, host);
        }

        /// <summary>RTSP genérico: usa o endereço como está; se houver usuário e o endereço não tiver credenciais, embute.</summary>
        static StreamAddress FromUrl(string url, string user, string pass)
        {
            var m = Regex.Match(url, @"^(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)(?<auth>[^@/]*@)?(?<rest>.*)$");
            if (!m.Success) return new StreamAddress(url, user, pass, url, "");
            string scheme = m.Groups["scheme"].Value, rest = m.Groups["rest"].Value;
            string host = Regex.Match(rest, @"^\[?([^\]/:?]+)").Groups[1].Value;
            string safe = scheme + rest;
            string mrl = url;
            if (!m.Groups["auth"].Success && user.Length > 0)
                mrl = scheme + Uri.EscapeDataString(user) + ":" + Uri.EscapeDataString(pass) + "@" + rest;
            return new StreamAddress(mrl, user, pass, safe, host);
        }

        /// <summary>
        /// Aceita o que o usuário colar ("http://algo.ddns-intelbras.com.br/", "192.168.0.10:80"...)
        /// e devolve só o nome ou IP. A porta RTSP é um campo separado.
        /// </summary>
        public static string CleanHost(string raw)
        {
            string h = (raw ?? "").Trim();
            int scheme = h.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) h = h.Substring(scheme + 3);
            int at = h.LastIndexOf('@');
            if (at >= 0) h = h.Substring(at + 1);
            int slash = h.IndexOfAny(new[] { '/', '?', '#' });
            if (slash >= 0) h = h.Substring(0, slash);
            if (h.StartsWith("["))
            {
                int end = h.IndexOf(']');
                return end > 0 ? h.Substring(1, end - 1) : h.Trim('[', ']');
            }
            // "host:porta" (só um ':'): tira a porta. IPv6 sem colchetes fica como está.
            if (h.Split(':').Length == 2) h = h.Substring(0, h.IndexOf(':'));
            return h.Trim().TrimEnd('.');
        }

        /// <summary>Mensagem de erro do formulário ou null se estiver tudo certo.</summary>
        public static string? Validate(Camera c)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) return "Dê um nome para a câmera.";
            if (c.Kind == "rtsp")
            {
                if (!Regex.IsMatch(c.MainUrl.Trim(), @"^[a-zA-Z][a-zA-Z0-9+.-]*://\S+$"))
                    return "Informe o endereço completo, por exemplo rtsp://192.168.0.50:554/stream.";
                if (c.SubUrl.Trim().Length > 0 && !Regex.IsMatch(c.SubUrl.Trim(), @"^[a-zA-Z][a-zA-Z0-9+.-]*://\S+$"))
                    return "O endereço da qualidade baixa não parece válido.";
                return null;
            }
            if (c.Kind == "p2p")
            {
                if ((c.Host ?? "").Trim().Length == 0) return "Informe o ID da nuvem (número de série) do gravador.";
                if (c.Channel is < 1 or > 256) return "O canal deve ser um número a partir de 1.";
                if (c.User.Trim().Length == 0) return "Informe o usuário do gravador (ex.: admin).";
                return null;
            }
            string host = CleanHost(c.Host);
            if (host.Length == 0) return "Informe o IP ou o endereço DDNS.";
            if (host.Contains(' ')) return "O endereço não pode ter espaços.";
            if (c.Port is < 1 or > 65535) return "A porta RTSP deve ficar entre 1 e 65535.";
            if (c.Kind == "intelbras" && c.Channel is < 1 or > 256) return "O canal deve ser um número a partir de 1.";
            if (c.Kind == "tapo" && c.User.Trim().Length == 0) return "Informe o usuário da \"Conta da câmera\" criada no app Tapo.";
            return null;
        }

        public static string KindName(string kind) => kind switch
        {
            "tapo" => "Tapo",
            "intelbras" => "Intelbras",
            "p2p" => "Intelbras P2P",
            _ => "RTSP"
        };

        /// <summary>Ícone (Segoe Fluent Icons) de cada tipo.</summary>
        public static string Glyph(string kind) => kind switch
        {
            "tapo" => "",       // webcam
            "intelbras" => "",  // gravador / monitor
            "p2p" => "",    // nuvem (Intelbras P2P)
            _ => ""             // vídeo
        };

        /// <summary>"Tapo · 192.168.0.20", "Intelbras · condominio.ddns · canal 3", "RTSP · 192.168.0.50".</summary>
        public static string Describe(Camera c)
        {
            string kind = KindName(c.Kind);
            if (c.Kind == "rtsp")
            {
                var a = FromUrl(c.MainUrl.Trim(), "", "");
                return a.Host.Length > 0 ? $"{kind} · {a.Host}" : kind;
            }
            if (c.Kind == "p2p") return $"{kind} · canal {c.Channel}";
            string host = CleanHost(c.Host);
            string text = host.Length > 0 ? $"{kind} · {host}" : kind;
            if (c.Kind == "intelbras") text += $" · canal {c.Channel}";
            return text;
        }
    }
}
