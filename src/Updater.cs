using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SecurityWin
{
    /// <summary>
    /// Atualização automática usando só o GitHub (mesma lógica do NotchyWin): consulta a última Release de
    /// jeansf/SecurityWin, compara com a versão do exe, baixa o MSI anexado, confere tamanho e SHA-256 e instala
    /// em silêncio (o MSI é por usuário, não pede administrador, fecha o app e reabre no fim).
    /// Só atualiza a cópia instalada pelo MSI.
    /// </summary>
    internal sealed class Updater
    {
        const string AppName = "SecurityWin";
        const string Repo = "jeansf/" + AppName;
        const string LatestApi = "https://api.github.com/repos/" + Repo + "/releases/latest";
        public const string ReleasesPage = "https://github.com/" + Repo + "/releases";

        static readonly HttpClient Http = CreateClient();

        readonly Func<bool> _enabled;
        readonly Action<string, string> _notify;
        readonly Action _quit;
        readonly Func<bool>? _inUse, _windowOpen;
        readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        readonly DispatcherTimer _retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        bool _busy;

        /// <param name="enabled">Opção "atualizar automaticamente" (lida a cada verificação).</param>
        /// <param name="notify">Aviso ao usuário (título, texto).</param>
        /// <param name="quit">Fecha o app direitinho antes do MSI trocar o exe.</param>
        /// <param name="inUse">Opcional: true quando não dá para fechar agora (ex.: chamada em andamento); adia 10 min.</param>
        /// <param name="windowOpen">Opcional: true se a janela principal está aberta (o app reabre com ela depois de atualizar).</param>
        public Updater(Func<bool> enabled, Action<string, string> notify, Action quit,
            Func<bool>? inUse = null, Func<bool>? windowOpen = null)
        {
            _enabled = enabled;
            _notify = notify;
            _quit = quit;
            _inUse = inUse;
            _windowOpen = windowOpen;
            _timer.Tick += async (_, _) => await CheckAsync(manual: false);
            _retry.Tick += async (_, _) =>
            {
                _retry.Stop();
                await CheckAsync(manual: false);
            };
        }

        /// <summary>Não dá para fechar o app agora: tenta de novo em 10 minutos.</summary>
        bool Postponed(Release latest, bool manual)
        {
            if (_inUse?.Invoke() != true) return false;
            _retry.Stop();
            _retry.Start();
            if (manual) _notify("Versão nova disponível: " + latest.Tag, "O " + AppName + " está em uso agora; a atualização fica para daqui a pouco.");
            return true;
        }

        /// <summary>Versão deste exe (vem do -p:Version do build; o CI usa a versão da Release).</summary>
        public static Version Current
        {
            get
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        public static string CurrentText => Current.ToString(3);

        /// <summary>True quando este exe é o instalado pelo MSI (o dev em dist\ não se atualiza).</summary>
        public static bool IsInstalledCopy
        {
            get
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Software\" + AppName);
                    if (key?.GetValue("InstallPath") is not string installed || installed.Length == 0) return false;
                    string a = Path.GetFullPath(installed).TrimEnd('\\');
                    string b = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
                    return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            }
        }

        static string DownloadFolder => Path.Combine(Path.GetTempPath(), AppName + "-update");

        /// <summary>Marca gravada antes de rodar o MSI, com a versão que vai ser instalada.</summary>
        static string MarkerFile => Path.Combine(Path.GetTempPath(), AppName + "-atualizado.txt");

        /// <summary>
        /// Chamado ao abrir: true se este início é o do MSI de uma atualização automática (marca recente
        /// com a versão deste exe). Apaga a marca. Serve para abrir quieto e avisar "atualizado";
        /// <paramref name="windowWasOpen"/> diz se a janela principal estava aberta antes.
        /// </summary>
        public static bool TakeUpdatedMarker(out bool windowWasOpen)
        {
            windowWasOpen = false;
            try
            {
                var file = new FileInfo(MarkerFile);
                if (!file.Exists) return false;
                string[] lines = File.ReadAllLines(file.FullName);
                bool recent = DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromMinutes(30);
                file.Delete();
                if (!recent || lines.Length == 0 || !Version.TryParse(lines[0].Trim(), out var v) || v != Current) return false;
                windowWasOpen = Array.Exists(lines, l => l.Trim() == "janela");
                return true;
            }
            catch { return false; }
        }

        /// <summary>Primeira verificação 20 s depois de abrir; depois a cada 6 horas.</summary>
        public void Start()
        {
            CleanOldDownloads();
            var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            first.Tick += async (_, _) =>
            {
                first.Stop();
                _timer.Start();
                await CheckAsync(manual: false);
            };
            first.Start();
        }

        /// <param name="manual">Pedido pelo menu: sempre dá uma resposta ao usuário.</param>
        public async Task CheckAsync(bool manual)
        {
            if (_busy) return;
            if (!manual && !_enabled()) return;
            _busy = true;
            try
            {
                var latest = await GetLatestAsync();
                if (latest == null)
                {
                    if (manual) _notify("Não foi possível verificar", "Não consegui consultar as versões em github.com/" + Repo + "/releases agora. Tente de novo mais tarde.");
                    return;
                }

                if (latest.Version <= Current)
                {
                    if (manual) _notify("Você já tem a versão mais nova", AppName + " v" + CurrentText);
                    return;
                }

                if (!IsInstalledCopy)
                {
                    if (manual)
                        _notify("Versão nova disponível: " + latest.Tag,
                            "A atualização automática só funciona no " + AppName + " instalado pelo instalador. Baixe em github.com/" + Repo + "/releases.");
                    return;
                }

                if (latest.MsiUrl == null) return;
                if (Postponed(latest, manual)) return;

                _notify("Atualizando o " + AppName, "Baixando a versão " + latest.Tag + "…");
                string? msi = await DownloadAsync(latest);
                if (msi == null)
                {
                    _notify("Não foi possível atualizar", "O download da versão " + latest.Tag + " falhou. O " + AppName + " tenta de novo mais tarde.");
                    return;
                }

                if (Postponed(latest, manual)) return; // começou a ser usado durante o download

                _notify("Atualizando o " + AppName, "Instalando a versão " + latest.Tag + ". O " + AppName + " fecha e reabre sozinho.");
                await Task.Delay(TimeSpan.FromSeconds(3)); // dá tempo de ver o aviso
                if (Postponed(latest, manual)) return;

                Log.Info("Instalando atualização " + latest.Tag + " a partir de " + msi);
                try
                {
                    string marker = latest.Version.ToString(3) + (_windowOpen?.Invoke() == true ? "\njanela" : "");
                    File.WriteAllText(MarkerFile, marker);
                }
                catch { /* só perde o aviso */ }
                Process.Start(new ProcessStartInfo("msiexec.exe", "/i \"" + msi + "\" /qn /norestart") { UseShellExecute = false });
                _quit(); // fecha direitinho antes do MSI trocar o exe
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                if (manual) _notify("Não foi possível verificar", "Veja o log em %AppData%\\" + AppName + "\\log.txt.");
            }
            finally
            {
                _busy = false;
            }
        }

        sealed class Release
        {
            public string Tag = "";
            public Version Version = new Version(0, 0, 0);
            public string? MsiUrl, MsiName, Sha256;
            public long MsiSize;
        }

        static async Task<Release?> GetLatestAsync()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var response = await Http.GetAsync(LatestApi, cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    // 404 = repositório privado (a API pública não enxerga sem token) ou nenhuma Release publicada
                    Log.Info("Verificação de atualização: GitHub respondeu " + (int)response.StatusCode + " para " + LatestApi);
                    return null;
                }
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = doc.RootElement;

                string tag = root.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed)) return null;
                if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
                if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

                var release = new Release
                {
                    Tag = tag,
                    Version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build))
                };

                foreach (var asset in root.GetProperty("assets").EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString() ?? "";
                    if (!name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) continue;
                    release.MsiName = name;
                    release.MsiUrl = asset.GetProperty("browser_download_url").GetString();
                    release.MsiSize = asset.GetProperty("size").GetInt64();
                    // o GitHub informa o SHA-256 dos arquivos da Release ("sha256:...")
                    if (asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String)
                    {
                        string d = digest.GetString() ?? "";
                        if (d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) release.Sha256 = d.Substring(7);
                    }
                    break;
                }
                return release;
            }
            catch (Exception ex)
            {
                Log.Info("Verificação de atualização falhou: " + ex.Message);
                return null;
            }
        }

        static async Task<string?> DownloadAsync(Release release)
        {
            string path = Path.Combine(DownloadFolder, Path.GetFileName(release.MsiName ?? AppName + ".msi"));
            try
            {
                Directory.CreateDirectory(DownloadFolder);
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                using (var response = await Http.GetAsync(release.MsiUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token))
                {
                    response.EnsureSuccessStatusCode();
                    await using var src = await response.Content.ReadAsStreamAsync(cts.Token);
                    await using var dst = File.Create(path);
                    await src.CopyToAsync(dst, cts.Token);
                }

                var info = new FileInfo(path);
                if (release.MsiSize > 0 && info.Length != release.MsiSize)
                {
                    Log.Info($"Atualização: tamanho diferente do esperado ({info.Length} != {release.MsiSize}).");
                    File.Delete(path);
                    return null;
                }

                if (release.Sha256 != null)
                {
                    string hash;
                    await using (var fs = File.OpenRead(path))
                        hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, cts.Token));
                    if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info("Atualização: SHA-256 não confere, download descartado.");
                        File.Delete(path);
                        return null;
                    }
                }
                return path;
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                try { File.Delete(path); } catch { /* ignore */ }
                return null;
            }
        }

        static void CleanOldDownloads()
        {
            try
            {
                if (Directory.Exists(DownloadFolder)) Directory.Delete(DownloadFolder, true);
            }
            catch { /* pode estar em uso pelo msiexec; tenta na próxima */ }
        }

        static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // cada chamada usa o próprio limite
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppName + "/" + CurrentText);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }
    }
}
