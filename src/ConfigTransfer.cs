using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SecurityWin
{
    /// <summary>
    /// Exporta e importa as câmeras num arquivo .json portável (backup ou levar para outro PC).
    /// As senhas no config.json são presas à máquina/usuário (DPAPI) e não funcionariam em outro
    /// lugar; por isso aqui elas vão em TEXTO LEGÍVEL e são recriptografadas ao importar. O arquivo
    /// exportado é sensível (contém senhas): guarde-o em local seguro.
    /// </summary>
    internal static class ConfigTransfer
    {
        const string Marker = "securitywin-cameras";

        sealed class ExportFile
        {
            [JsonPropertyName("formato")] public string Format { get; set; } = Marker;
            [JsonPropertyName("versao")] public int Version { get; set; } = 1;
            [JsonPropertyName("exportadoEm")] public string ExportedAt { get; set; } = "";
            [JsonPropertyName("colunas")] public string Columns { get; set; } = "auto";
            [JsonPropertyName("transporte")] public string Transport { get; set; } = "tcp";
            [JsonPropertyName("bufferMs")] public int BufferMs { get; set; } = 500;
            [JsonPropertyName("cameras")] public List<ExportCamera> Cameras { get; set; } = new();
        }

        /// <summary>Câmera no arquivo exportado (senha em texto, para ser portável).</summary>
        sealed class ExportCamera
        {
            [JsonPropertyName("nome")] public string Name { get; set; } = "";
            [JsonPropertyName("tipo")] public string Kind { get; set; } = "tapo";
            [JsonPropertyName("endereco")] public string Host { get; set; } = "";
            [JsonPropertyName("portaRtsp")] public int Port { get; set; } = 554;
            [JsonPropertyName("usuario")] public string User { get; set; } = "";
            [JsonPropertyName("senhaTexto")] public string Password { get; set; } = "";
            [JsonPropertyName("canal")] public int Channel { get; set; } = 1;
            [JsonPropertyName("urlPrincipal")] public string MainUrl { get; set; } = "";
            [JsonPropertyName("urlSecundaria")] public string SubUrl { get; set; } = "";
            [JsonPropertyName("ativa")] public bool Enabled { get; set; } = true;
        }

        static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true,
        };

        /// <summary>Resultado de uma importação válida.</summary>
        public sealed class ImportResult
        {
            public List<Camera> Cameras { get; } = new();
            public string Columns { get; set; } = "auto";
            public string Transport { get; set; } = "tcp";
            public int BufferMs { get; set; } = 500;
        }

        /// <summary>Gera o JSON de exportação (senhas descriptografadas para texto).</summary>
        public static string Export(Settings s)
        {
            var f = new ExportFile
            {
                ExportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Columns = s.Columns,
                Transport = s.Transport,
                BufferMs = s.BufferMs,
            };
            foreach (var c in s.Cameras)
                f.Cameras.Add(new ExportCamera
                {
                    Name = c.Name,
                    Kind = c.Kind,
                    Host = c.Host,
                    Port = c.Port,
                    User = c.User,
                    Password = c.Password, // descriptografa aqui (texto legível no arquivo)
                    Channel = c.Channel,
                    MainUrl = c.MainUrl,
                    SubUrl = c.SubUrl,
                    Enabled = c.Enabled,
                });
            return JsonSerializer.Serialize(f, Json);
        }

        /// <summary>
        /// Lê um arquivo exportado. Cada câmera recebe um id novo e a senha é recriptografada com o
        /// DPAPI desta máquina. Devolve false se o arquivo não for uma exportação válida.
        /// </summary>
        public static bool TryImport(string text, out ImportResult result)
        {
            result = new ImportResult();
            try
            {
                var f = JsonSerializer.Deserialize<ExportFile>(text, Json);
                if (f == null || f.Format != Marker || f.Cameras == null) return false;
                result.Columns = f.Columns;
                result.Transport = f.Transport;
                result.BufferMs = f.BufferMs;
                foreach (var ec in f.Cameras)
                {
                    if (ec == null) continue;
                    var c = new Camera
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = ec.Name ?? "",
                        Kind = ec.Kind ?? "rtsp",
                        Host = ec.Host ?? "",
                        Port = ec.Port,
                        User = ec.User ?? "",
                        Channel = ec.Channel,
                        MainUrl = ec.MainUrl ?? "",
                        SubUrl = ec.SubUrl ?? "",
                        Enabled = ec.Enabled,
                    };
                    c.Password = ec.Password ?? ""; // recriptografa com o DPAPI desta máquina
                    result.Cameras.Add(c);
                }
                return result.Cameras.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                return false;
            }
        }
    }
}
