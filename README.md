# SecurityWin

Todas as suas câmeras de segurança numa tela só, no Windows. Câmeras **Tapo**, gravadores e câmeras **Intelbras** (DVR/NVR) e qualquer câmera com endereço **RTSP** aparecem juntas num mosaico. Dê dois cliques em uma para vê-la em tela grande, com som.

Mesmo visual e jeito de usar do [NotchyWin](https://github.com/jeansf/NotchyWin) e do [AudioWin](https://github.com/jeansf/AudioWin).

![Mosaico](docs/mosaico.png)

## O que faz

- **Mosaico automático**: as câmeras se arrumam para ficar o maior possível na janela. Também dá para fixar 1, 2, 3 ou 4 por linha. **Arraste** uma câmera para mudar a ordem.
- **Tela grande**: dois cliques numa câmera para ver em qualidade alta, com som (botão de alto-falante). Use ← → para trocar de câmera e Esc para voltar.
- **Tela cheia**: F11 ou dois cliques no vídeo.
- **Leve**: no mosaico, cada câmera usa a qualidade baixa (o segundo fluxo da câmera). Com 1 ou 2 câmeras grandes na tela, ele passa sozinho para a alta.
- **Reconecta sozinho** se a câmera ou a internet cair (tenta de novo em 3 s, 6 s, 12 s… até 30 s).
- **Foto**: salva o quadro atual em `Imagens\SecurityWin`.
- **Bandeja**: fechar a janela deixa o app na bandeja e **desconecta as câmeras**, para não gastar internet. Clique no ícone para abrir. O menu lista as câmeras.
- **Senhas criptografadas** com o DPAPI do Windows: só o seu usuário, neste computador, consegue ler.

![Tela grande](docs/tela-grande.png)

## Adicionando câmeras

Clique em **+** (ou em *Adicionar câmera*), escolha o tipo e use **Testar** para ver a imagem antes de salvar.

![Cadastro de câmera](docs/camera.png)

### Tapo (TP-Link)

1. No app **Tapo**, abra a câmera › ⚙ Configurações › **Configurações avançadas** › **Conta da câmera** e crie um usuário e uma senha. Essa conta é só da câmera, não é a sua conta TP-Link.
2. No SecurityWin, informe o **IP da câmera** (veja no app Tapo, em *Informações do dispositivo*), a porta `554`, o usuário e a senha.

Ele usa `rtsp://IP:554/stream1` na tela grande e `/stream2` no mosaico. Câmeras Tapo **a bateria** e as campainhas não têm RTSP.
Dica: reserve um **IP fixo** para cada câmera no roteador, para o endereço não mudar.

### Intelbras P2P (nuvem, sem o SIM Next)

Para gravadores Intelbras (DVR/NVR) de qualquer lugar — o condomínio, por exemplo — **pela nuvem**, sem liberar portas e **sem precisar do SIM Play / SIM Next aberto**. O app sobe a conexão P2P sozinho.

Escolha o tipo **Intelbras P2P** e informe:
- o **ID da nuvem** (o número de série que aparece no app da Intelbras, em *Intelbras Cloud*, ex.: `ABC1234567DEF`);
- o **usuário** e a **senha** do gravador (de preferência um usuário só de visualização, não o `admin`);
- o **canal** da câmera — aceita vários de uma vez (`1-8` ou `1,3,5`), criando uma câmera por canal ("Nome · canal N").

A conexão passa pelos servidores da Intelbras e pode levar alguns segundos para subir. No mosaico cada câmera usa o fluxo leve; clique nela para ver em **alta qualidade** (até 1080p). Como todos os canais dividem um único túnel, ver muitos em alta ao mesmo tempo depende do *upload* do local.

> Este tipo precisa das chaves do cliente Intelbras, que **não acompanham o código-fonte** (veja [Compilar](#compilar)). Nas versões já compiladas (o `.exe`/instalador) ele vem pronto.

### Intelbras / RTSP na rede local ou com porta liberada

Se o gravador está na mesma rede, por VPN, ou com a porta RTSP redirecionada, use o tipo **RTSP** (abaixo) com o endereço completo:
`rtsp://usuario:senha@endereço:554/cam/realmonitor?channel=N&subtype=0` (alta) ou `subtype=1` (baixa).

### RTSP (qualquer outra câmera)

Cole o endereço completo, por exemplo `rtsp://192.168.0.50:554/stream`. Se a câmera tiver um segundo fluxo mais leve, coloque-o no campo da qualidade baixa: o mosaico fica mais leve. Se o endereço já tiver usuário e senha embutidos, deixe esses campos vazios.

## Gerenciar câmeras

Pelo ⚙ da janela ou pelo menu da bandeja. Ali dá para:
- tirar uma câmera do mosaico sem apagá-la (chave);
- mudar a ordem (setas ou arrastando a linha);
- editar e remover (o x pede um segundo clique);
- **exportar e importar** as câmeras num arquivo `.json` (ícones no rodapé), para backup ou para levar a outro computador. O arquivo leva as senhas **em texto**: guarde-o com cuidado. Ao importar, você escolhe entre substituir as câmeras atuais ou adicionar às que já existem.

Em **TCP / UDP** você escolhe como o vídeo viaja. **TCP** (padrão) é mais estável, principalmente fora de casa. **UDP** tem um pouco menos de atraso na rede local.

![Gerenciar câmeras](docs/gerenciar.png)

## Instalar

Baixe o `SecurityWin-x.y.z-x64.msi` na página de [Releases](https://github.com/jeansf/SecurityWin/releases) e abra. Ele instala só para o seu usuário (não pede administrador) e não precisa do .NET instalado.

O app não inicia com o Windows por padrão. Para ligar, use o menu da bandeja › *Iniciar com o Windows (na bandeja)*. Ele abre só na bandeja, sem conectar as câmeras até você abrir a janela.

### Atualização automática

Uns 20 segundos depois de abrir, e depois a cada 6 horas, o SecurityWin consulta a última [Release](https://github.com/jeansf/SecurityWin/releases) no GitHub. Se houver versão nova, ele avisa com uma notificação, baixa o MSI, confere o tamanho e o SHA-256 informados pelo GitHub e instala em silêncio. O app fecha e reabre já atualizado; o mosaico só volta a abrir se estava aberto antes.

- Para checar na hora: menu da bandeja › **Procurar atualizações**. A versão instalada aparece no topo do menu.
- Para desligar: menu da bandeja › **Atualizar automaticamente** (opção `atualizarAutomaticamente` no `config.json`).
- Só a cópia instalada pelo MSI se atualiza. Quem roda o SecurityWin compilado na própria máquina (`dist\`) só recebe o aviso de que há versão nova.
- O GitHub só deixa consultar as Releases sem login se o repositório for **público**.

## Compilar

Com o [.NET SDK](https://dotnet.microsoft.com/download) 8 ou mais novo, dê dois cliques em `COMPILAR.bat`. O programa fica em `dist\SecurityWin.exe` (precisa do .NET Desktop Runtime 8+). O instalador sai com:

```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1 -Version 1.0.0
```

O vídeo usa o [LibVLC](https://www.videolan.org/vlc/libvlc.html) (via LibVLCSharp, LGPL 2.1), que vai embutido no exe.

### Tipo "Intelbras P2P" ao compilar do código-fonte

O túnel do tipo **Intelbras P2P** é implementado no próprio app (`src/P2p`), sem biblioteca do fabricante; o protocolo está descrito em [docs/protocolo-p2p.md](docs/protocolo-p2p.md). Ele só precisa do endereço do servidor e das chaves do cliente Intelbras, que são do fabricante e **não estão no repositório**. Sem elas o app compila e roda normalmente — só esse tipo de câmera fica indisponível (os demais funcionam).

Para habilitá-lo numa compilação própria, copie `src/native/p2p.key.example` para `src/native/p2p.key` e preencha com o servidor e as chaves do túnel. Ao compilar, o arquivo é **embutido dentro do exe** (não fica solto ao lado dele); o app lê essas chaves de dentro do próprio exe.

## Arquivos

| O quê | Onde |
|---|---|
| Configuração (câmeras, senhas criptografadas) | `%AppData%\SecurityWin\config.json` |
| Registro de erros | `%AppData%\SecurityWin\log.txt` |
| Fotos | `Imagens\SecurityWin` |

## Licença

MIT. Veja [LICENSE](LICENSE).
