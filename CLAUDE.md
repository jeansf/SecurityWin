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
- `SecurityWin.exe --mosaico-teste <saida.txt>`: toca **todas as câmeras do mosaico** da configuração real ao mesmo tempo (40 s ou `SECURITYWIN_TESTE_SEGUNDOS`) e grava, por câmera, fps, quadros do VLC × da tela, `pulosChegada`/`pulosTela`, travadas e buffer. `SECURITYWIN_TESTE_JANELA=1` abre a janela real (mede o desenho; aparece no monitor, não salva imagem); `SECURITYWIN_TESTE_ALTA=1` usa a qualidade alta. Sem janela o WPF só atualiza ~32 vezes/s, então os pulos na tela só valem com janela. Grava `<saida>.vlc.log` (pode ter senha): apague. O arquivo de saída não tem nome, endereço nem senha.

## Instalador e CI

- Repositório previsto: `git@github.com:jeansf/SecurityWin.git`. Licença MIT (`LICENSE`), autor Jean Fernandes (@jeansf). Git nesta máquina: MinGit em `%USERPROFILE%\Tools\MinGit\cmd\git.exe` (fora do PATH), push via SSH.
- `installer/`: WiX Toolset 5 (`SecurityWin.Installer.wixproj` + `Package.wxs`), mesmo molde do AudioWin. MSI **por usuário** em `%LocalAppData%\Programs\SecurityWin`, atalho no menu Iniciar, `util:CloseApplication`, abre o app no fim. Diferente dos irmãos, **não** grava o `Run` (iniciar com o Windows é opção da bandeja). **Nunca mude o `UpgradeCode`**; não reutilize GUIDs fixos.
- `installer/build.ps1 -Version X.Y.Z`: publica self-contained em `publish/` e gera `out/SecurityWin-X.Y.Z-x64.msi`. Mesmo script do CI.
- `.github/workflows/build.yml`: push na `main` publica Release `v<maior>.<menor>.<run>`; tag `vX.Y.Z` publica essa versão; PR só compila.
- **Tipo P2P no CI**: o passo "Preparar o p2p.key do tipo Intelbras P2P" roda `installer/native-secrets.ps1`, que gera `src/native/p2p.key` dos Secrets (`P2P_SVRADDR/SVRPORT/SVRKEY/PASSWD`). Sem os Secrets, não faz nada (build sem o tipo P2P). Não há mais DLL do fabricante (o Secret `P2P_DLL_PASSWORD` sobrou e pode ser apagado).
- **p2p.key é EMBUTIDO no exe** (`EmbeddedResource` com `LogicalName="p2p.key"` no csproj, `Exists(...)` condicional), **não** copiado solto para a saída: assim as Releases não trazem um `.key` à mão ao lado do exe. `P2pTunnel.LoadKeys` lê primeiro o recurso embutido (`GetManifestResourceStream("p2p.key")`) e cai para um `p2p.key` solto ao lado do exe só como alternativa de desenvolvimento. **Não é criptografia**: quem desmontar o exe ainda extrai as chaves (são fixas do fabricante, não credenciais do usuário; a senha do DVR vai só na URL RTSP). O arquivo continua no `.gitignore`.
- O WiX falha com `WIX0216 ... 0x57` se a pasta do projeto tiver caminho muito longo: gere o MSI de uma pasta com caminho curto.

## Vídeo (o que é diferente dos irmãos)

- **LibVLC** (`LibVLCSharp` + `VideoLAN.LibVLC.Windows`). O csproj liga só x64 (`VlcWindowsX86Enabled`/`VlcWindowsArm64Enabled` = false) e exclui pastas de plugins que o app não usa (`VlcWindowsX64ExcludeFiles`): o exe caiu de 300 MB para ~85 MB. Ao excluir mais plugins, rode os dois `--autoteste` (tela e uma câmera real). Os plugins `spu` ficam: sem eles o VLC enche o log de erros de opções `marq-*`/`logo-*`.
- Arquivo único com `IncludeAllContentForSelfExtract`: a pasta `libvlc\win-x64` vai dentro do exe e é extraída no primeiro uso; `VideoEngine` chama `Core.Initialize(AppContext.BaseDirectory\libvlc\win-x64)`.
- **Sem janela nativa do VLC** (`VideoView` usa HwndHost, que não funciona em janela transparente e não deixa pôr nada por cima). `CameraPlayer` usa os callbacks de vídeo (`SetVideoFormatCallbacks`/`SetVideoCallbacks`, formato `RV32`): o VLC decodifica num buffer e o `Display` copia o quadro para uma **fila de exibição** (até 10 quadros); a interface tira da fila para um `WriteableBitmap` (`Bgr32`). O vídeo aparece como `ImageBrush` no fundo de um `Border` (assim respeita o canto arredondado).
- **Ritmo constante na tela** (`FrameSink.Present`, chamado em `CompositionTarget.Rendering`, ou seja, a cada atualização do monitor): as câmeras entregam quadros em ritmo irregular (dois colados, depois um intervalo dobrado) e isso aparecia como "carro se teletransportando". A fila guarda ~250 ms de reserva e solta um quadro por intervalo médio da câmera, acelerando 15% se a reserva cresce e segurando se esvazia. Junto com isso, o VLC roda com `--no-drop-late-frames --no-skip-frames`: um canal de 30 qps do iMHDX tinha carimbos de tempo irregulares e o VLC descartava ~1 em 8 quadros como "atrasado". Medido com 8 câmeras na janela: pulos na tela de ~15–40 por câmera em 45 s para 0–1 (o canal irregular, ~6).
- **Nunca chame `Stop()`/`Dispose()` do `MediaPlayer` na thread da interface nem dentro de eventos do VLC**: trava. `ReleasePlayer` faz isso num `Task.Run`. Eventos do VLC (`EncounteredError`, `EndReached`, `Playing`) só fazem `BeginInvoke`/`Task.Run`. `_session` invalida callbacks de players antigos.
- **Nunca use `:no-audio`**: gravadores Intelbras/Dahua (testado num iMHDX) aceitam o login e abrem a sessão, mas **não mandam vídeo** se a faixa de áudio não for configurada (`live555: no data received in 10s`). Sem som = `SetAudioOutput("adummy")`; com som = `Mute`, reaplicado no evento `Playing` (antes disso o VLC ignora).
- Credenciais vão na URL (escapadas) e também em `:rtsp-user`/`:rtsp-pwd`. Senha recusada vira o estado `AuthFailed` ("Usuário ou senha recusados"), casado pelo host (`VideoEngine.DialogRaised`). Com credenciais informadas o VLC **não** abre diálogo: `WatchAuthFailure` junta as mensagens de log do live555 "authentication failed" + "Failed to connect with rtsp://host…" (mesma thread). Caso comum: Tapo cadastrada com a conta TP-Link em vez da "Conta da câmera".
- **Buffer automático (fluidez × atraso)**: cada player começa com `max(1000, Settings.BufferMs)` ms (ou o que aquela câmera já aprendeu, pela `BufferKey` = id + `:alta`/`:baixa`) e passa `:live-caching`/`:network-caching`/`:clock-jitter` = esse valor. O `FrameSink` mede o intervalo entre quadros na thread do VLC; engasgo = intervalo > 4× a média e > 400 ms. Com 3 engasgos em 30 s, `AdaptBuffer` sobe o buffer 60% (até 5000, no máximo a cada 20 s) e reconecta. Estável por 3 min, a próxima conexão usa 20% a menos (mín. 400). O aprendido fica só na memória. Não volte a `:clock-jitter=0`/`:clock-synchro=0` (era a "baixa latência" antiga: qualquer oscilação virava engasgo) nem ao padrão do VLC (5000 ms, ~5 s de atraso). Para testar: `--p2p-teste` grava `fps`, `maiorIntervaloMs`, `travadas250/500`, `bufferMs`, `bufferSubiu`; `SECURITYWIN_TESTE_ENGASGO=1` simula engasgos.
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
| `P2pTunnel.cs` | Túnel P2P da Intelbras: porta local → gravador (UPnP ou UDP). Protocolo em `P2p/` (ver seção abaixo). |
| `P2p/P2pWire.cs` | Cifra TEA e leitura/escrita dos campos dos pacotes. |
| `P2p/P2pCloud.cs` | Servidores da nuvem: lista (5001), escolha (1000), registro/batimento (1012), consulta UPnP (1101), pedido de conexão (1004). |
| `P2p/P2pLink.cs` | Túnel UDP: furo de NAT (hello 2000/2001/2002) e canais (`[u16 canal][u16 tipo][u32 tam]`, controle 0xff01/0xff02). |
| `P2p/VdtStream.cs` | Transporte confiável sobre UDP (`12 01 10 tipo`: dados, ack com lista de faltas, sonda, batimento, MTU, fim). |
| `MainWindow.xaml(.cs)` | Mosaico (`WrapPanel` com `TileWidth/TileHeight` calculados em `ApplyLayout`; no quadro: 1 clique seleciona/foca, 2 cliques abrem em tela grande, **arrastar reordena**), tela grande (`OpenFocus`/`CloseFocus`, ← →, som, foto), tela cheia (F11), aviso rápido (`ShowBanner`), menu de contexto dos quadros. Fechar = esconder. |
| `ManageWindow.xaml(.cs)` | Lista de câmeras: chave "no mosaico", ordem (setas **ou arrastar** a linha), editar, remover (segundo clique), busca, TCP/UDP, **exportar/importar** (ícones no rodapé). |
| `ConfigTransfer.cs` | Exporta/importa as câmeras num `.json` portável. Senhas em texto no arquivo (o DPAPI é preso à máquina) e recriptografadas ao importar. |
| `CameraEditWindow.xaml(.cs)` | Cadastro (Tapo / Intelbras P2P / RTSP), dicas por tipo, **Testar** (prévia em qualidade baixa). |
| `TrayIcon.cs` | Ícone e menu escuro da bandeja: câmeras (abre em tela grande), Abrir, Adicionar, Gerenciar, iniciar com o Windows, pasta das fotos, Sair. |
| `DemoCapture.cs` | `--captura` e `--autoteste` (acima). |
| `Theme.xaml` | Tema escuro dos irmãos + `Input`, `PasswordInput`, `FieldLabel`, `DangerBtn`. |
| `Native.cs` | Cantos/moldura escura do Windows 11, abrir URI/programa, `AutoStart`. |
| `Updater.cs` | Atualização automática pelo GitHub (mesmo código do NotchyWin, AudioWin e IntercomWin; só mudam `AppName` e o namespace): 20 s após abrir e a cada 6 h lê `releases/latest` de `jeansf/SecurityWin`, compara com a versão do exe (`-p:Version`), baixa o `.msi` para `%TEMP%\SecurityWin-update`, confere tamanho e `digest` SHA-256, grava a marca `%TEMP%\SecurityWin-atualizado.txt` (versão + se o mosaico estava aberto), roda `msiexec /i … /qn` e chama `App.Quit()`. O MSI reabre o app **sem** `--bandeja`: `TakeUpdatedMarker` faz ele ficar na bandeja se o mosaico estava fechado e avisa "atualizado". Só atualiza a cópia instalada (`HKCU\Software\SecurityWin\InstallPath`). Opção `atualizarAutomaticamente`; itens "Atualizar automaticamente"/"Procurar atualizações" e versão no topo do menu da bandeja; avisos por balão (`TrayIcon.ShowBalloon`). **A API pública do GitHub só enxerga Releases de repositório público** (privado = 404, logado). |

Cadastro Intelbras/P2P com vários canais (`1-8`, `1,3,5`): `CameraEditWindow.Results` traz uma câmera por canal ("Nome · canal N"); só para câmera nova. O "Testar" usa o primeiro canal.

## Tipo "Intelbras P2P" (nuvem, sem o SIM Next)

O tipo `p2p` alcança um gravador Intelbras pela nuvem ("Intelbras Cloud"), **sem o SIM Next e sem liberar portas**: o próprio app sobe o túnel P2P com uma **implementação própria do protocolo** (pasta `src/P2p`, sem DLL do fabricante; substituiu a `libt2u.dll` do SDK, que tinha o mesmo comportamento). O aparelho é achado pelo **ID da nuvem (número de série)**, guardado em `Camera.Host`; `P2pTunnel` mapeia o RTSP (554) do gravador numa porta local `127.0.0.1` e o `CameraSource` monta o endereço normal a partir dela. O canal aceita vários (`1-8`, `1,3,5`), igual ao Intelbras local.

- **`src/P2pTunnel.cs`**: `EnsurePort(serial, 554)` reaproveita/refaz o túnel por `serial:porta`. Primeiro pergunta ao servidor pela **porta UPnP** do gravador (TCP + `CONNECT 127.0.0.1:554 HTTP/1.1` com `T2uClient: 121`; depois é TCP puro); se não houver, sobe o **túnel UDP** (`P2pLink`). `EnsurePort` pode demorar alguns segundos: o `CameraPlayer` resolve o endereço **fora da thread da interface** (`Start(Func<StreamAddress>...)`) e, enquanto o túnel não sobe, o `StreamAddress.Unavailable` faz o player tentar de novo.
- **Protocolo** (mensagens `0x2012 + id`, little-endian; partes cifradas com TEA de 32 voltas usando os 16 primeiros bytes do próprio pacote como chave): lista de servidores 5001/5002 em `svraddr:svrport` → escolha pelo primeiro 1000/1001 (porta 1251; traz nosso IP público) → registro 1012/1013 a cada 25 s (chave do servidor cifrada + uuid aleatório) → UPnP 1101/1102 (`serial|1|ip|porta`) → pedido de conexão 1004 (com MD5 de `passwd`) e resposta 1005; o aparelho manda o 1004 dele pelo socket do registro → hello 2000/2001 até furar o NAT → 2002 e, por cima, o vdt (`VdtStream`). **Especificação completa** (layouts byte a byte, tempos, vetor de teste da cifra) em `docs/protocolo-p2p.md`: mexeu no protocolo, atualize-a.
- **Fora do repositório** (veja `.gitignore`): `src/native/p2p.key` (servidor + chaves do cliente Intelbras). O csproj copia para a saída se existir. Sem ele o app compila e roda; só o tipo P2P fica indisponível (`P2pTunnel.Available` = false). Modelo em `src/native/p2p.key.example`. **Nunca** comitar nem imprimir as chaves (nem no log).
- Não implementado: o modo *relay* (servidor intermediário, para quando os dois lados têm NAT simétrico) e o IPv6. Se aparecer um caso assim, o túnel UDP falha com "não foi possível furar o NAT".
- O tipo `intelbras` (RTSP local/DDNS) saiu do seletor do cadastro (o rádio fica oculto, só para editar câmeras antigas); o back-end ainda entende `intelbras` para compatibilidade.

## Limitações conhecidas

- P2P: cada gravador abre **um** túnel; muitos canais em alta qualidade ao mesmo tempo esbarram no *upload* do local. O mosaico usa o stream secundário (leve) de propósito; a tela grande usa o principal (até 1080p).
- Tapo a bateria e campainhas não têm RTSP.
- Não grava vídeo (só fotos).

## Histórico

- 2026-12-13: versão inicial (mosaico, tela grande, tela cheia, fotos, cadastro com teste, bandeja, MSI e CI). Testado com o vídeo da tela e com um gravador Intelbras iMHDX por RTSP via internet (resolvido o caso "sessão abre, mas não chega vídeo" com `:no-audio`).
- 2026-12-13: campo Canal do Intelbras aceita vários canais (`1-8`, `1,3,5`) e cria uma câmera por canal.
- 2026-12-13: tipo "Intelbras P2P" (nuvem, sem SIM Next); exportar/importar config; baixa latência (`clock-jitter=0`); mosaico com clique=seleciona / duplo=tela grande / arrastar=reordena; Gerenciar com arrastar; CI injeta os arquivos P2P via Secrets (libt2u cifrada + `p2p.key`).
- 2026-12-13: túnel P2P reimplementado em C# (`src/P2p`), sem a `libt2u.dll` (e sem o `.enc` nem o `encrypt-native.ps1`). Testado com o iMHDX: caminho UPnP e túnel UDP (5 canais ao mesmo tempo, 15% de perda simulada sem corromper o fluxo, 40 s ocioso). O túnel UDP sobe em ~0,8 s.
- 2026-12-14: buffer automático por câmera no lugar da "baixa latência" fixa (buffer de 500 ms + `clock-jitter=0`), que engasgava em rede instável.
- 2026-12-14: fila de exibição em ritmo constante + VLC sem descartar quadro atrasado (movimento sem saltos); `--mosaico-teste`.
- 2026-12-14: histórico do git reescrito (force push) antes de abrir o repositório: autor com e-mail noreply (o repo tem `user.email` local = `jeansf@users.noreply.github.com`; nunca comitar com o Gmail), serial real do gravador trocado pelo exemplo `ABC1234567DEF` (nunca use dados reais em exemplos), `libt2u.dll.enc` removida de todos os commits. Backup do histórico antigo em `Downloads\_backup-git` (fora do repo; contém os dados sensíveis).
- 2026-12-14: atualização automática pelas Releases do GitHub (`Updater.cs`, opção `atualizarAutomaticamente`, "Procurar atualizações", versão no topo do menu da bandeja).
