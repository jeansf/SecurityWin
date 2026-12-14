# SecurityWin — guia para quem for mexer no código

App de bandeja (WPF, .NET 8) que mostra câmeras de segurança (Tapo, Intelbras/Dahua, RTSP genérico) num mosaico, com tela grande por câmera. Mesmo estilo visual e convenções dos projetos irmãos NotchyWin e AudioWin. O guia do usuário está em `README.md` (prints em `docs/`).

O dono do projeto fala português: responda, nomeie textos da interface e escreva comentários em português do Brasil.

## Compilar e rodar

```powershell
Get-Process SecurityWin -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet publish "src\SecurityWin.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o "dist"
Start-Process ".\dist\SecurityWin.exe"
```

- Mesmo comando do `COMPILAR.bat`. Feche o app antes (exe travado). Instância única (mutex `SecurityWin.SingleInstance`); uma segunda cópia avisa a primeira (evento `SecurityWin.Abrir`) para abrir a janela e se fecha.
- `--bandeja`: inicia só na bandeja (é o que o "iniciar com o Windows" grava no `Run`). Sem argumento, abre a janela.
- O aviso `WFAC010` é inofensivo. Erros de XAML só aparecem quando a janela abre: depois de mexer em XAML, rode o `--captura` e olhe as imagens.
- Logs: `%AppData%\SecurityWin\log.txt` (`Log.Error(ex)` / `Log.Info(...)`, em `Settings.cs`). **Nunca registre `StreamAddress.Mrl`** (tem usuário e senha); use `Safe`.

### Modos escondidos (`DemoCapture.cs`)

- `SecurityWin.exe --captura <pasta>`: salva `mosaico.png`, `tela-grande.png`, `gerenciar.png` e `camera.png` com câmeras de exemplo (cenas desenhadas no código, sem rede, pasta de dados temporária). Use para **regerar os prints de `docs/`**. Nunca tire print das câmeras reais.
- `SecurityWin.exe --autoteste "<endereço>[|:opção|:opção]" <saida.txt>`: toca o endereço sem janela por 10 s (ou `SECURITYWIN_TESTE_SEGUNDOS`) e grava `quadros=`, `resolucao=`, `estado=`. Também grava o log completo do VLC em `<saida.txt>.vlc.log`, **que pode conter a senha**: apague depois. Para testar sem câmera: `"screen://|:screen-width=1280|:screen-height=720|:screen-fps=15"` (a tela inteira com vários monitores passa do limite do VLC e falha).
- `SecurityWin.exe --exportar <arquivo.json>` / `--importar <arquivo.json>`: backup por linha de comando (mesma lógica do `ConfigTransfer`; `--importar` **substitui** as câmeras). Sem janela. Não atualiza uma instância já aberta.
- `SecurityWin.exe --p2p-teste <serial> <canal> <saida.txt>`: testa o túnel P2P integrado (usuário/senha via `SECURITYWIN_P2P_USER`/`_PASS`; `SECURITYWIN_P2P_HIGH=0` para o stream secundário). Diagnóstico.

## Instalador e CI

- Repositório previsto: `git@github.com:jeansf/SecurityWin.git`. Licença MIT (`LICENSE`), autor Jean Fernandes (@jeansf). Git nesta máquina: MinGit em `%USERPROFILE%\Tools\MinGit\cmd\git.exe` (fora do PATH), push via SSH.
- `installer/`: WiX Toolset 5 (`SecurityWin.Installer.wixproj` + `Package.wxs`), mesmo molde do AudioWin. MSI **por usuário** em `%LocalAppData%\Programs\SecurityWin`, atalho no menu Iniciar, `util:CloseApplication`, abre o app no fim. Diferente dos irmãos, **não** grava o `Run` (iniciar com o Windows é opção da bandeja). **Nunca mude o `UpgradeCode`**; não reutilize GUIDs fixos.
- `installer/build.ps1 -Version X.Y.Z`: publica self-contained em `publish/` e gera `out/SecurityWin-X.Y.Z-x64.msi`. Mesmo script do CI.
- `.github/workflows/build.yml`: push na `main` publica Release `v<maior>.<menor>.<run>`; tag `vX.Y.Z` publica essa versão; PR só compila.
- **Tipo P2P no CI**: o passo "Preparar arquivos do tipo Intelbras P2P" roda `installer/native-secrets.ps1`, que gera o `p2p.key` dos Secrets (`P2P_SVRADDR/SVRPORT/SVRKEY/PASSWD`) e decifra `src/native/libt2u.dll.enc` com `P2P_DLL_PASSWORD`. Sem os Secrets, não faz nada (build sem o tipo P2P). O `.enc` (AES-256-CBC, PBKDF2) é versionado; a `libt2u.dll` em claro **não**. Para regerar o `.enc`: `installer/encrypt-native.ps1 -Password <senha>` (a mesma senha vai no Secret `P2P_DLL_PASSWORD`).
- O WiX falha com `WIX0216 ... 0x57` se a pasta do projeto tiver caminho muito longo: gere o MSI de uma pasta com caminho curto.

## Vídeo (o que é diferente dos irmãos)

- **LibVLC** (`LibVLCSharp` + `VideoLAN.LibVLC.Windows`). O csproj liga só x64 (`VlcWindowsX86Enabled`/`VlcWindowsArm64Enabled` = false) e exclui pastas de plugins que o app não usa (`VlcWindowsX64ExcludeFiles`): o exe caiu de 300 MB para ~85 MB. Ao excluir mais plugins, rode os dois `--autoteste` (tela e uma câmera real). Os plugins `spu` ficam: sem eles o VLC enche o log de erros de opções `marq-*`/`logo-*`.
- Arquivo único com `IncludeAllContentForSelfExtract`: a pasta `libvlc\win-x64` vai dentro do exe e é extraída no primeiro uso; `VideoEngine` chama `Core.Initialize(AppContext.BaseDirectory\libvlc\win-x64)`.
- **Sem janela nativa do VLC** (`VideoView` usa HwndHost, que não funciona em janela transparente e não deixa pôr nada por cima). `CameraPlayer` usa os callbacks de vídeo (`SetVideoFormatCallbacks`/`SetVideoCallbacks`, formato `RV32`): o VLC decodifica num buffer, a exibição copia para um segundo buffer e a interface copia para um `WriteableBitmap` (`Bgr32`). O vídeo aparece como `ImageBrush` no fundo de um `Border` (assim respeita o canto arredondado).
- **Nunca chame `Stop()`/`Dispose()` do `MediaPlayer` na thread da interface nem dentro de eventos do VLC**: trava. `ReleasePlayer` faz isso num `Task.Run`. Eventos do VLC (`EncounteredError`, `EndReached`, `Playing`) só fazem `BeginInvoke`/`Task.Run`. `_session` invalida callbacks de players antigos.
- **Nunca use `:no-audio`**: gravadores Intelbras/Dahua (testado num iMHDX) aceitam o login e abrem a sessão, mas **não mandam vídeo** se a faixa de áudio não for configurada (`live555: no data received in 10s`). Sem som = `SetAudioOutput("adummy")`; com som = `Mute`, reaplicado no evento `Playing` (antes disso o VLC ignora).
- Credenciais vão na URL (escapadas) e também em `:rtsp-user`/`:rtsp-pwd`. Senha recusada vira o estado `AuthFailed` ("Usuário ou senha recusados"), casado pelo host (`VideoEngine.DialogRaised`). Com credenciais informadas o VLC **não** abre diálogo: `WatchAuthFailure` junta as mensagens de log do live555 "authentication failed" + "Failed to connect with rtsp://host…" (mesma thread). Caso comum: Tapo cadastrada com a conta TP-Link em vez da "Conta da câmera".
- **Baixa latência ao vivo**: o VLC adia a exibição em até `clock-jitter=5000` ms (os ~5 s de atraso clássicos). `BuildAndPlay` passa `:clock-jitter=0`, `:clock-synchro=0` e `:live-caching`/`:network-caching = BufferMs`. Mexeu nisso? Teste em tela grande (P2P) e numa Tapo local.
- Reconexão: erro/fim → 3, 6, 12, 24, 30 s. Vigia: sem quadro em 20 s (conectando ou ao vivo) → reconecta.
- Mosaico usa a qualidade baixa (Tapo `/stream2`, Intelbras `subtype=1`, RTSP `urlSecundaria`) com largura máx. 960; se o quadro passar de 900 DIP, troca para a alta. Tela grande: alta, até 2560, com som (mudo de início).
- Janela fechada ou minimizada = todos os players parados (economia de banda).

## Armadilhas

- WPF + WinForms juntos (WinForms só no ícone da bandeja e em `Screen` na tela cheia, com alias `WinForms.`/`Drawing.`). `ImplicitUsings` desligado, `Nullable` ligado. `MediaPlayer` existe no WPF e no LibVLC: em `Video.cs` há um alias.
- Não chame uma classe de `Startup` (colide com o evento `Application.Startup`): por isso é `AutoStart`.
- `MainWindow` não é transparente (vídeo em janela em camadas pesa): usa `WindowChrome` sem borda + cantos do Windows 11 (`Native.StyleWindow`). Maximizada, compensa a margem com `SystemParameters.WindowResizeBorderThickness`. As janelas de diálogo (`ManageWindow`, `CameraEditWindow`) seguem o molde transparente dos irmãos.
- Valores de texto comparados como string: `tipo` = `tapo|intelbras|p2p|rtsp`, `colunas` = `auto|1|2|3|4`, `transporte` = `tcp|udp`. Mudou um valor? Grep em todos os usos (inclusive `Settings.Normalize`, que descarta tipo desconhecido).
- `MainWindow` trabalha com **cópias** das câmeras (`Camera.Clone()`); qualquer mudança passa por `App.SaveSettings()`, que dispara `CamerasChanged` e remonta o mosaico.

## Arquitetura (`src/`)

| Arquivo | Papel |
|---|---|
| `App.xaml(.cs)` | Entrada. Instância única, `App.Settings`, bandeja, `ShowMain(cameraId?)`, `OpenManage()`, `OpenEditor(camera?, owner)`, `SaveSettings()` (+ evento `CamerasChanged`), `--captura`, `--autoteste`, `--bandeja`. |
| `Settings.cs` | `Camera` (chaves em português; senha via `Secret`), `Settings` (`config.json`, `Normalize()`), `Secret` (DPAPI, escopo do usuário), `Log`. |
| `CameraSource.cs` | Monta os endereços (`StreamAddress`: `Mrl` com senha, `Safe` sem), `CleanHost` (aceita `http://ddns/`), `Validate`, textos e ícones por tipo. |
| `Video.cs` | `VideoEngine` (LibVLC único, diálogos, log de depuração) e `CameraPlayer` (callbacks → `WriteableBitmap`, estados `Idle/Connecting/Live/Retrying/AuthFailed`, reconexão, vigia, foto em PNG; `Start` aceita um resolvedor de endereço para o P2P). |
| `P2pTunnel.cs` | Túnel P2P da Intelbras via `libt2u.dll` (ver seção acima). Arquivos proprietários fora do repositório. |
| `MainWindow.xaml(.cs)` | Mosaico (`WrapPanel` com `TileWidth/TileHeight` calculados em `ApplyLayout`; no quadro: 1 clique seleciona/foca, 2 cliques abrem em tela grande, **arrastar reordena**), tela grande (`OpenFocus`/`CloseFocus`, ← →, som, foto), tela cheia (F11), aviso rápido (`ShowBanner`), menu de contexto dos quadros. Fechar = esconder. |
| `ManageWindow.xaml(.cs)` | Lista de câmeras: chave "no mosaico", ordem (setas **ou arrastar** a linha), editar, remover (segundo clique), busca, TCP/UDP, **exportar/importar** (ícones no rodapé). |
| `ConfigTransfer.cs` | Exporta/importa as câmeras num `.json` portável. Senhas em texto no arquivo (o DPAPI é preso à máquina) e recriptografadas ao importar. |
| `CameraEditWindow.xaml(.cs)` | Cadastro (Tapo / Intelbras P2P / RTSP), dicas por tipo, **Testar** (prévia em qualidade baixa). |
| `TrayIcon.cs` | Ícone e menu escuro da bandeja: câmeras (abre em tela grande), Abrir, Adicionar, Gerenciar, iniciar com o Windows, pasta das fotos, Sair. |
| `DemoCapture.cs` | `--captura` e `--autoteste` (acima). |
| `Theme.xaml` | Tema escuro dos irmãos + `Input`, `PasswordInput`, `FieldLabel`, `DangerBtn`. |
| `Native.cs` | Cantos/moldura escura do Windows 11, abrir URI/programa, `AutoStart`. |

Cadastro Intelbras/P2P com vários canais (`1-8`, `1,3,5`): `CameraEditWindow.Results` traz uma câmera por canal ("Nome · canal N"); só para câmera nova. O "Testar" usa o primeiro canal.

## Tipo "Intelbras P2P" (nuvem, sem o SIM Next)

O tipo `p2p` alcança um gravador Intelbras pela nuvem ("Intelbras Cloud"), **sem o SIM Next e sem liberar portas**: o próprio app sobe o túnel P2P reaproveitando a biblioteca nativa `libt2u.dll` do SDK. O aparelho é achado pelo **ID da nuvem (número de série)**, guardado em `Camera.Host`; `P2pTunnel` mapeia o RTSP (554) do gravador numa porta local `127.0.0.1` e o `CameraSource` monta o endereço normal a partir dela. O canal aceita vários (`1-8`, `1,3,5`), igual ao Intelbras local.

- **`src/P2pTunnel.cs`**: P/Invoke de `libt2u.dll` (`t2u_init`, `t2u_add_port_v3`, `t2u_port_status`, `t2u_del_port`), com reaproveitamento/reconexão do túnel por `serial:porta`. `EnsurePort` pode demorar alguns segundos: o `CameraPlayer` resolve o endereço **fora da thread da interface** (`Start(Func<StreamAddress>...)`) e, enquanto o túnel não sobe, o `StreamAddress.Unavailable` faz o player tentar de novo.
- **Arquivos proprietários, fora do repositório** (veja `.gitignore`): `src/native/libt2u.dll` e `src/native/p2p.key` (servidor + chaves do cliente Intelbras). O csproj copia os dois para a saída se existirem. Sem eles o app compila e roda; só o tipo P2P fica indisponível (`P2pTunnel.Available` = false). Modelo em `src/native/p2p.key.example`. **Nunca** comitar esses dois nem imprimir as chaves.
- O tipo `intelbras` (RTSP local/DDNS) saiu do seletor do cadastro (o rádio fica oculto, só para editar câmeras antigas); o back-end ainda entende `intelbras` para compatibilidade.

## Limitações conhecidas

- P2P: cada gravador abre **um** túnel; muitos canais em alta qualidade ao mesmo tempo esbarram no *upload* do local. O mosaico usa o stream secundário (leve) de propósito; a tela grande usa o principal (até 1080p).
- Tapo a bateria e campainhas não têm RTSP.
- Não grava vídeo (só fotos).

## Histórico

- 2026-12-13: versão inicial (mosaico, tela grande, tela cheia, fotos, cadastro com teste, bandeja, MSI e CI). Testado com o vídeo da tela e com um gravador Intelbras iMHDX por RTSP via internet (resolvido o caso "sessão abre, mas não chega vídeo" com `:no-audio`).
- 2026-12-13: campo Canal do Intelbras aceita vários canais (`1-8`, `1,3,5`) e cria uma câmera por canal.
- 2026-12-13: tipo "Intelbras P2P" (nuvem, sem SIM Next); exportar/importar config; baixa latência (`clock-jitter=0`); mosaico com clique=seleciona / duplo=tela grande / arrastar=reordena; Gerenciar com arrastar; CI injeta os arquivos P2P via Secrets (libt2u cifrada + `p2p.key`).
