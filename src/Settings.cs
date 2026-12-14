using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SecurityWin
{
    /// <summary>
    /// Uma câmera cadastrada. <see cref="Kind"/>: "tapo" | "intelbras" | "rtsp" (comparado como texto em vários arquivos).
    /// A senha fica criptografada com o DPAPI do Windows (só este usuário, nesta máquina, consegue ler).
    /// </summary>
    internal sealed class Camera
    {
        [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
        [JsonPropertyName("nome")] public string Name { get; set; } = "";
        [JsonPropertyName("tipo")] public string Kind { get; set; } = "tapo";
        /// <summary>IP ou nome (DDNS) da câmera ou do gravador.</summary>
        [JsonPropertyName("endereco")] public string Host { get; set; } = "";
        [JsonPropertyName("portaRtsp")] public int Port { get; set; } = 554;
        [JsonPropertyName("usuario")] public string User { get; set; } = "";
        [JsonPropertyName("senha")] public string PasswordProtected { get; set; } = "";
        /// <summary>Canal do gravador (Intelbras), começando em 1.</summary>
        [JsonPropertyName("canal")] public int Channel { get; set; } = 1;
        /// <summary>RTSP genérico: endereço completo da qualidade alta.</summary>
        [JsonPropertyName("urlPrincipal")] public string MainUrl { get; set; } = "";
        /// <summary>RTSP genérico: endereço da qualidade baixa (opcional; usado no mosaico).</summary>
        [JsonPropertyName("urlSecundaria")] public string SubUrl { get; set; } = "";
        [JsonPropertyName("ativa")] public bool Enabled { get; set; } = true;

        [JsonIgnore]
        public string Password
        {
            get => Secret.Unprotect(PasswordProtected);
            set => PasswordProtected = Secret.Protect(value);
        }

        public Camera Clone() => (Camera)MemberwiseClone();
    }

    /// <summary>Configuração salva em %AppData%\SecurityWin\config.json.</summary>
    internal sealed class Settings
    {
        [JsonPropertyName("cameras")] public List<Camera> Cameras { get; set; } = new();
        /// <summary>"auto" (cabe tudo na janela) ou "1".."4" (colunas fixas, com rolagem).</summary>
        [JsonPropertyName("colunas")] public string Columns { get; set; } = "auto";
        /// <summary>"tcp" (mais estável) | "udp" (menos atraso, pode falhar fora de casa).</summary>
        [JsonPropertyName("transporte")] public string Transport { get; set; } = "tcp";
        /// <summary>
        /// Buffer inicial mínimo em ms. O buffer de verdade é ajustado sozinho por câmera (ver
        /// <see cref="CameraPlayer"/>): começa em pelo menos 1 s e cresce se a imagem engasgar.
        /// </summary>
        [JsonPropertyName("bufferMs")] public int BufferMs { get; set; } = 500;
        /// <summary>Ao abrir (e a cada 6 h) procura versão nova no GitHub e instala sozinho (só na cópia instalada pelo MSI).</summary>
        [JsonPropertyName("atualizarAutomaticamente")] public bool AutoUpdate { get; set; } = true;

        static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>Pasta de dados alternativa (modo --captura).</summary>
        public static string? FolderOverride { get; set; }

        public static string Folder
        {
            get
            {
                string dir = FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SecurityWin");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        static string FilePath => Path.Combine(Folder, "config.json");

        public static Settings Load(out bool firstRun)
        {
            firstRun = !File.Exists(FilePath);
            if (firstRun) return new Settings();
            try
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
                s.Normalize();
                return s;
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                return new Settings();
            }
        }

        public void Normalize()
        {
            Cameras ??= new();
            Cameras.RemoveAll(c => c == null);
            foreach (var c in Cameras)
            {
                if (string.IsNullOrWhiteSpace(c.Id)) c.Id = Guid.NewGuid().ToString("N");
                if (c.Kind != "tapo" && c.Kind != "intelbras" && c.Kind != "rtsp" && c.Kind != "p2p") c.Kind = "rtsp";
                if (c.Port is < 1 or > 65535) c.Port = 554;
                if (c.Channel < 1) c.Channel = 1;
                c.Name ??= ""; c.Host ??= ""; c.User ??= ""; c.PasswordProtected ??= ""; c.MainUrl ??= ""; c.SubUrl ??= "";
            }
            if (Columns != "auto" && Columns != "1" && Columns != "2" && Columns != "3" && Columns != "4") Columns = "auto";
            if (Transport != "tcp" && Transport != "udp") Transport = "tcp";
            BufferMs = Math.Clamp(BufferMs, 100, 5000);        }

        public void Save()
        {
            try
            {
                Normalize();
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex) { Log.Error(ex); }
        }
    }

    /// <summary>Criptografia das senhas com o DPAPI do Windows (escopo do usuário atual).</summary>
    internal static class Secret
    {
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SecurityWin.v1");

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            try
            {
                byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(data);
            }
            catch (Exception ex) { Log.Error(ex); return ""; }
        }

        public static string Unprotect(string protectedText)
        {
            if (string.IsNullOrEmpty(protectedText)) return "";
            try
            {
                byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch (Exception ex) { Log.Error(ex); return ""; }
        }
    }

    internal static class Log
    {
        static readonly object Gate = new();

        public static void Info(string message) => Write("INFO", message);
        public static void Error(Exception ex) => Write("ERRO", ex.ToString());

        static void Write(string level, string message)
        {
            try
            {
                lock (Gate)
                {
                    string path = Path.Combine(Settings.Folder, "log.txt");
                    if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                    File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
                }
            }
            catch { /* sem log, sem drama */ }
        }
    }
}
