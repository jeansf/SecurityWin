# Protocolo do túnel P2P Intelbras (substituto da `libt2u.dll`)

Especificação do que o SecurityWin implementa em `src/P2p/` e `src/P2pTunnel.cs` para alcançar um
gravador Intelbras pela nuvem ("Intelbras Cloud") sem o SDK do fabricante. Foi obtida por engenharia
reversa da `libt2u.dll` (biblioteca "LIBT2U" sobre "libvvnat", versão de protocolo 121) e por captura
de tráfego, e validada contra um gravador iMHDX real. Serve de base para portar a outra linguagem.

O objetivo final é o mesmo da função `t2u_add_port_v3` da DLL: abrir uma **porta TCP local** que leva
cada conexão aceita até uma porta TCP do gravador (normalmente o RTSP, 554), vista do lado do
gravador como `127.0.0.1:porta`.

> Os valores de `svrkey` e `passwd` (chaves do cliente Intelbras) não estão neste documento nem no
> repositório. Eles ficam no arquivo `p2p.key` (ver `src/native/p2p.key.example`).

---

## 1. Visão geral

```
                       servidores da nuvem (UDP)
                 ┌──────────────────────────────────┐
  cliente ──────►│ 5001 lista │ 1000 escolha │ 1012 registro │ 1101 UPnP │ 1004 conexão │
                 └──────────────────────────────────┘
                              │ repassa 1004
                              ▼
                          gravador
```

1. **Descoberta** (socket UDP "principal"): pede a lista de servidores (5001) ao endereço configurado,
   manda uma sonda (1000) a todos e fica com o que responde primeiro. A resposta da sonda traz o nosso
   IP público.
2. **Registro** (mesmo socket): 1012 a cada ~25 s. É por esse registro que o servidor sabe para onde
   repassar mensagens do gravador ao nosso uuid.
3. **Caminho A, porta UPnP** (preferido, é TCP puro): pergunta ao servidor (1101) se o gravador abriu
   uma porta UPnP no roteador dele. Se sim, cada conexão local vira uma conexão TCP para
   `ip_publico:porta_upnp` com um `CONNECT 127.0.0.1:554 HTTP/1.1`. **Não precisa de registro nem de
   sessão P2P**: só da consulta 1101.
4. **Caminho B, túnel UDP** (quando não há UPnP ou ele não responde):
   1. Socket UDP novo (o "socket do túnel"). Manda o pedido de conexão (1004) ao servidor por ele, e o
      servidor responde 1005.
   2. O gravador responde com o 1004 dele (endereços público e local), que chega pelo **socket
      principal** (o registrado).
   3. Troca de "hello" (2000/2001) entre os dois lados para furar o NAT. Com o túnel de pé, envia 2002.
   4. Sobre o mesmo socket roda o **vdt**, um transporte confiável sobre UDP. Dentro do vdt vão
      **quadros** multiplexados: um canal por conexão TCP local.

## 2. Convenções

| Item | Regra |
|---|---|
| Mensagens de controle (servidor e hello) | Começam com `12 20` (u16 LE `0x2012`) + u16 LE com o id. Inteiros em **little-endian**. |
| Pacotes vdt | Começam com `12 01 10 <tipo>`. Inteiros em **big-endian** (ordem de rede). |
| Quadros dentro do vdt | Cabeçalho em **little-endian**. Os corpos de controle têm campos em big-endian (ver §7). |
| Strings | String C (ASCII, terminada em `\0`) num campo de tamanho fixo; o resto é zero (ou lixo, que deve ser ignorado). |
| `time` | Segundos desde 1970 (u32). `usec` = microssegundos do segundo atual. |
| Versão | `121` (`0x79`). Vai em vários campos e no cabeçalho `T2uClient`. |
| uuid do cliente | 32 dígitos hexadecimais minúsculos aleatórios, novos a cada execução (ex.: `0c7ecfe689d44d4fd0caddab9b035c2d`). |
| uuid do gravador | O "ID da nuvem" (número de série), ex.: `ABC1234567DEF`. |
| Tipo de NAT | 1 global, 2 cone completo, 3 restrito, 4 restrito por porta, 5 simétrico. O cliente sempre anuncia **4**. |
| Plataforma | `3` (Windows). |

Endereços e portas são todos IPv4. A DLL também tem campos IPv6, sempre zerados aqui.

### 2.1 Cifra TEA

A cifra é TEA padrão: 32 voltas, delta `0x9e3779b9`, blocos de 8 bytes em modo ECB, palavras de 32 bits
**little-endian**. A chave de 16 bytes são **os 16 primeiros bytes do próprio pacote**: o cabeçalho
com `time`, os valores aleatórios etc. Quem recebe decifra usando os 16 primeiros bytes do pacote
recebido. O tamanho cifrado é sempre múltiplo de 8, completado com zeros.

```
k0..k3 = u32le(chave[0..16])
cifrar(v0, v1):  soma = 0
  32x: soma += 0x9e3779b9
       v0 += ((v1 << 4) + k0) ^ (v1 + soma) ^ ((v1 >> 5) + k1)
       v1 += ((v0 << 4) + k2) ^ (v0 + soma) ^ ((v0 >> 5) + k3)
decifrar(v0, v1): soma = 0xc6ef3720   (0x9e3779b9 * 32)
  32x: v1 -= ((v0 << 4) + k2) ^ (v0 + soma) ^ ((v0 >> 5) + k3)
       v0 -= ((v1 << 4) + k0) ^ (v1 + soma) ^ ((v1 >> 5) + k1)
       soma -= 0x9e3779b9
```

Todas as operações são em u32 com estouro (*wrap-around*). Blocos incompletos no fim não são
cifrados.

**Vetor de teste** (conferido no C# e numa implementação independente em Python):

```
chave   = 00 01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f
claro   = 41 42 43 44 45 46 47 48 00 00 00 00 00 00 00 00   ("ABCDEFGH" + 8 zeros)
cifrado = a0 36 84 2e 48 4b b7 d0 5f ec a6 17 70 27 f7 21
```

### 2.2 Entradas (arquivo `p2p.key`)

| Chave | Uso |
|---|---|
| `svraddr` | Nome do servidor de descoberta (resolvido por DNS; usar todos os IPv4 que vierem). |
| `svrport` | Porta da descoberta (1250). Os servidores da lista atendem na 1251. |
| `svrkey` | Chave do cliente. Vai cifrada no registro (1012). |
| `passwd` | "Senha de canal" do SDK. Vai como MD5 no pedido de conexão (1004). **Não é** a senha do gravador: essa só vai no RTSP. |

---

## 3. Mensagens com o servidor

Offsets em hexadecimal; `u16`/`u32` em LE; `str[n]` = string C num campo de n bytes.

### 3.1 Lista de servidores: 5001 → 5002

Enviar a **cada IP** resolvido de `svraddr`, na porta `svrport`. Esperar a primeira resposta (~1,5 s)
e repetir até 3x. Basta uma resposta.

**5001** (16 bytes)

| Off | Tipo | Valor |
|---|---|---|
| 0 | u16,u16 | `0x2012`, `5001` (`12 20 89 13`) |
| 4 | u32 | time |
| 8 | bytes | `01 00 32 00` (fixo) |
| C | bytes | `01 00 00 00` (fixo) |

**5002** (algumas centenas de bytes)

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 20 8a 13` |
| 4..F | | cabeçalho (é a chave da cifra; o cliente não interpreta) |
| 10 | u32 | tamanho do texto |
| 14 | bytes | texto cifrado com TEA (chave = bytes 0..15). Decifrar `(tamanho do pacote - 20)` arredondado para baixo a múltiplo de 8 |

O texto decifrado (até `tamanho` ou o primeiro `\0`) tem uma linha por servidor:
`ip:porta|dominio|ipv6\n`, por exemplo `38.250.250.19:1251||`. Usar só as linhas com IPv4 e porta
diferente de 0. Na prática vêm ~29 servidores, todos na porta 1251. Se nada vier, use os próprios IPs
de `svraddr` na porta `svrport + 1`.

### 3.2 Escolha do servidor e IP público: 1000 → 1001

Enviar a **todos** os servidores da lista e ficar com o primeiro que responder. Esse servidor
(ip:porta de origem da resposta) é usado em todo o resto. Esperar 1,5 s e repetir até 3x.

**1000** (12 bytes): `12 20 e8 03` | u32 time | u16 aleatório | `08 00`.

**1001** (pelo menos 22 bytes)

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 20 e9 03` |
| 4 | str[16] | **nosso IP público**, como o servidor o vê |
| 14.. | | não usado pelo cliente |

### 3.3 Registro e batimento: 1012 → 1013

Enviar ao servidor escolhido e repetir a cada `intervalo` segundos (vem na resposta, normalmente 25).
Se ficar ~3 intervalos sem resposta, refazer a descoberta. Na primeira vez, esperar 1,5 s e repetir
até 3x.

**1012** (160 bytes)

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 20 f4 03` |
| 4 | u32 | time |
| 8 | u32 | aleatório |
| C | u32 | aleatório |
| 10 | 32 bytes | `svrkey` como string C completada com zeros até 32 bytes, **cifrada com TEA** (chave = bytes 0..15 deste pacote) |
| 30 | str[100] | uuid do cliente |
| 94 | u32 | 121 |
| 98 | u32 | tipo de NAT (4) |
| 9C | u32 | plataforma (3) |

**1013**: `12 20 f5 03` | 4 bytes | **u32 intervalo em segundos** no offset 8 | resto não usado. O
cliente só lê o intervalo (aceita entre 5 e 600 s). Qualquer 1013 conta como registro em dia.

### 3.4 Porta UPnP do gravador: 1101 → 1102

Enviar de um **socket UDP novo** (descartável) ao servidor escolhido. Esperar 1,5 s e repetir até 3x.

**1101**

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 20 4d 04` |
| 4 | u32 | time |
| 8 | u32 | usec |
| C | u32 | 0 |
| 10 | u16 | tamanho do texto com o `\0` (serial + 1) |
| 12 | u16 | tamanho cifrado (anterior arredondado para múltiplo de 8) |
| 14 | bytes | `serial\0` completado com zeros e **cifrado com TEA** (chave = bytes 0..15) |

**1102**: mesmo formato (`12 20 4e 04`). Decifrado, o texto é `serial|estado|ip|porta`, por exemplo
`ABC1234567DEF|1|203.0.113.7|39689`. Há porta UPnP se o serial confere, `estado == 1` e `porta != 0`.
O tamanho do texto está no `0x10` e o cifrado no `0x12`, como no pedido.

### 3.5 Pedido de conexão: 1004 → 1005

Enviado pelo **socket do túnel** (§5), não pelo principal: o servidor anota o endereço público desse
socket e o repassa ao gravador. Esperar 1,5 s e repetir até 3x.

**1004** (588 bytes = `0x24c`; os campos não citados ficam zerados)

| Off | Tipo | Nosso pedido | No 1004 que vem do gravador |
|---|---|---|---|
| 0 | | `12 20 ec 03` | idem |
| 4 | u32 | msgid aleatório (1..65535) | msgid do gravador |
| 8 | str[100] | nosso uuid | serial do gravador |
| 6C | str[100] | serial do gravador | nosso uuid |
| D0 | str[16] | vazio | **IP público** do gravador |
| E0 | u16 | 0 | **porta pública** do gravador |
| E2 | u16 | porta local do socket do túnel | **porta local** do gravador |
| E4 | str[100] | nosso IP na rede local | **IP local** do gravador (ex.: `192.168.1.108`) |
| 148 | u32 | 0 | **nosso msgid** (é por ele que se casa a resposta) |
| 14C | str[16] | vazio | IP do relay (não usado aqui) |
| 15C | u16 | 0 | porta do relay (não usada aqui) |
| 160 | u32 | time | time |
| 164 | u32 | 121 | versão do gravador |
| 168 | u32 | tipo de NAT (4) | tipo de NAT dele |
| 16C | str[100] | nosso IP público + `","` (ex.: `198.51.100.4,`); vazio se ainda não conhecido | IP público dele |
| 1D4 | str[36] | **MD5 de `passwd` em hexadecimal minúsculo** (32 caracteres) | |

No envio, os campos não listados ficam zerados (entre eles, os de IPv6). Na recepção, o cliente lê só
os campos marcados em negrito na última coluna e ignora o resto. Aceite só pacotes com os 588 bytes
completos.

**1005** (chega no socket do túnel): `12 20 ed 03` | u32 msgid (o nosso) | **u32 resultado** no
offset 8 | resto não usado. Com `resultado == 1` o pedido foi aceito e repassado. Outro valor
significa que o aparelho está indisponível (offline, serial errado…).

O **1004 do gravador** chega em seguida pelo **socket principal**, o registrado no §3.3. É
identificado pelo campo `0x148` igual ao nosso msgid. Prazo usado: 8 s.

---

## 4. Caminho A: porta UPnP (TCP)

Para cada conexão local aceita:

1. Conectar via TCP em `ip:porta` da resposta 1102 (prazo de 5 s).
2. Enviar:
   ```
   CONNECT 127.0.0.1:554 HTTP/1.1\r\n
   Host: 127.0.0.1:554\r\n
   T2uClient: 121\r\n
   Content-Length: 0\r\n
   \r\n
   ```
3. Ler a resposta até `\r\n\r\n`, **byte a byte**, para não consumir dados do RTSP que venham logo
   depois. Esperado: `HTTP/1.1 200 OK\r\n\r\n`.
4. Daí em diante, copiar os bytes nos dois sentidos até um dos lados fechar.

O SecurityWin testa uma conexão dessas antes de escolher este caminho. Se uma conexão falhar depois,
o mapeamento é refeito na próxima chamada (a porta pode ter mudado, o gravador pode ter reiniciado…).

---

## 5. Caminho B: túnel UDP (furo de NAT)

Criar um socket UDP novo, em porta livre. Tudo deste caminho passa por ele: 1004/1005, hello e vdt.

### 5.1 Sequência

1. Enviar 1004 (§3.5) e esperar 1005 com resultado 1.
2. Esperar o 1004 do gravador, que chega pelo socket principal.
3. Montar os alvos:
   - `IP local : porta local` do gravador (`0xE4`:`0xE2`), tipo de destino **1** (rede local);
   - `IP público : porta pública` (`0xD0`:`0xE0`), tipo de destino **2** (internet);
   - `IP público : porta pública + 1`, tipo 2 (palpite para NAT que avança a porta; a DLL também tenta).
4. A cada 500 ms, por até ~10 s, mandar um **hello 2000** para cada alvo. `snum` = número da rodada.
5. Ao mesmo tempo, responder a todo hello 2000 vindo do gravador com um **2001**. O endereço de origem
   desse hello também vira candidato a par.
6. O túnel está de pé quando chega, de um dos candidatos, qualquer um destes. Para o 2002 e o vdt,
   basta o **IP** ser de um candidato: a porta pode ser outra, por causa do NAT.
   - um **2001** com `0x74 == 0` e serial no `0x08`;
   - um **2002**;
   - um pacote **vdt** (`12 01 10 ..`). O gravador considera o túnel de pé assim que recebe o nosso
     2001 e já começa a mandar batimentos vdt.

   O endereço de origem desse pacote é o **par** do túnel: o vdt só conversa com ele.
7. Enviar um **2002** ao par e iniciar o vdt (§6).

No teste, do envio do 1004 até o túnel de pé foram cerca de 0,7 s.

### 5.2 Hello 2000 / 2001 (184 bytes)

| Off | Tipo | Valor no 2000 (pedido) |
|---|---|---|
| 0 | | `12 20 d0 07` |
| 4 | u32 | msgid de quem envia (o nosso, o mesmo do 1004) |
| 8 | str[100] | uuid de quem envia |
| 6C | u32 | snum (rodada: 0, 1, 2…) |
| 70 | u32 | 121 |
| 74 | u32 | **1 = pedido**, 0 = resposta |
| 78 | u32 | tipo de destino: 1 rede local, 2 internet |
| 7C | str[60] | `"ip:porta"` do destino para o qual o pacote foi enviado |

**2001** = cópia do 2000 recebido com estas mudanças:
- id `2001` (`12 20 d1 07`);
- `0x04` = nosso msgid;
- `0x08` = nosso uuid (zerar os 100 bytes antes);
- `0x70` = 121;
- `0x74` = 0.

O resto (snum, tipo de destino e a string `ip:porta`) fica como veio. Responder para o endereço de
origem do 2000. Para validar um hello do gravador, basta conferir que `0x08` é o serial.

### 5.3 Batimento do túnel 2002 e encerramento 2004

**2002** (24 bytes): `12 20 d2 07` | u32 contador | u32 121 | u32 1 | u32 0 | u32 0. É enviado uma
vez quando o túnel sobe. Com o vdt ativo, os batimentos passam a ser os do vdt (§6.6).

**2004**: o par encerrou o túnel. Fechar tudo.

---

## 6. vdt: transporte confiável sobre UDP

Todos os pacotes começam com `12 01 10 <tipo>`; os números seguintes são **big-endian**. O tamanho
máximo de um datagrama é 1400 bytes, com até 1384 de dados.

| Tipo | Nome | Tamanho |
|---|---|---|
| 0 | batimento | 20 |
| 1 | resposta ao batimento | 20 |
| 2 | dados | 16 + dados |
| 3 | confirmação (ack) | 16 + 4 × faltas |
| 4 | sonda | 16 |
| 5 | teste de MTU | variável (até 1400) |
| 6 | resposta ao teste de MTU | 16 |
| 7 | encerramento | 12 |

### 6.1 Dados (tipo 2)

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 01 10 02` |
| 4 | u32 BE | seq (começa em **1** e sobe 1 por pacote, em cada sentido) |
| 8 | u16 BE | tamanho dos dados |
| A | u8 | 1 = último pacote de um bloco enviado de uma vez (informativo) |
| B | u8 | nº de reenvios deste pacote (0 no primeiro envio) |
| C | u8 | **janela**: quantos pacotes o receptor junta antes de confirmar |
| D | 3 bytes | zero |
| 10 | | dados |

O receptor junta os dados por ordem de seq e entrega como um fluxo contínuo (os limites de pacote
não importam). O SecurityWin põe janela = 5 enquanto ainda há dados na fila e **1 no último pacote da
fila** e nos reenvios, o que força confirmação imediata. Para quem lê, o que importa é respeitar o
valor que vier.

### 6.2 Confirmação (tipo 3)

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 01 10 03` |
| 4 | u16 BE | vagas livres no receptor (informativo) |
| 6 | u16 BE | **n** = quantidade de seqs faltando |
| 8 | u32 BE | **ack** = maior seq recebido |
| C | u32 | 0 |
| 10 | n × u32 BE | seqs faltando, em ordem crescente |

Semântica, do lado de quem enviou os dados: **todo seq ≤ ack que não está na lista de faltas está
entregue** e sai do buffer de reenvio. Os que estão na lista são marcados para reenvio. Por isso a
lista precisa cobrir **todos** os buracos até `ack`. Se houver faltas demais para um pacote (o
SecurityWin limita a 340), reduza `ack` para logo antes da primeira falta que não coube.

Quando o receptor confirma:
- sempre que juntou `janela` pacotes desde a última confirmação (janela = byte `0x0C` do pacote de
  dados que acabou de chegar, mínimo 1);
- ou quando o seq recebido passou de `último ack enviado + janela`;
- ou ao receber uma sonda (tipo 4);
- e o SecurityWin também reenvia a confirmação a cada 50 ms enquanto houver buracos.

Duplicatas (seq já entregue ou já guardado) são descartadas, mas contam para a janela, de modo que
geram confirmação. É isso que destrava um transmissor que perdeu a confirmação.

### 6.3 Sonda (tipo 4)

`12 01 10 04` | **u32 BE último seq enviado** no offset 4 | resto ignorado.

O gravador usa a sonda para descobrir perdas no fim de uma rajada, quando não vem mais nenhum pacote
que revele o buraco. O receptor responde na hora com uma confirmação cuja lista de faltas inclui
também os seqs entre o maior recebido e o seq da sonda.

O SecurityWin não envia sondas: reenvia por tempo (§6.5). Mas responde às sondas do gravador.

### 6.4 Teste de MTU (tipos 5 e 6)

O gravador manda tipos 5 grandes (até 1400 bytes) para testar o tamanho que passa pela rede. Basta
devolver os **16 primeiros bytes** do pacote com o tipo trocado para 6. O SecurityWin não testa MTU:
envia no máximo 1024 bytes de dados por pacote, que basta para os comandos RTSP.

### 6.5 Reenvio

Do lado de quem transmite, guardar cada pacote de dados até ser confirmado. A cada ~20 ms:
- reenviar o pacote que veio na lista de faltas, se o último envio tiver mais de `rtt + 50 ms`;
- reenviar o pacote que ficou sem confirmação mais que `max(4 × rtt, 400 ms)`;
- a cada reenvio, incrementar o byte `0x0B`;
- com mais de 40 reenvios do mesmo pacote, dar o túnel como caído.

Limite de pacotes em voo: o valor "vagas totais" do último batimento do par (§6.6), limitado a 32.
Antes do primeiro batimento, 32.

### 6.6 Batimento (tipos 0 e 1)

**Tipo 0** (20 bytes):

| Off | Tipo | Valor |
|---|---|---|
| 0 | | `12 01 10 00` |
| 4 | u32 BE | time |
| 8 | u32 BE | usec |
| C | u32 BE | contador (sobe quando chega a resposta com o mesmo valor) |
| 10 | u16 BE | vagas totais do receptor (o cliente original anuncia 357) |
| 12 | u16 BE | vagas livres |

**Tipo 1**: devolver **o mesmo pacote** de 20 bytes com o tipo trocado para 1. Ao receber um tipo 0,
use as "vagas totais" do par como limite de pacotes em voo.

Ritmo: enviar um batimento se não houve resposta nos últimos 5 s, no máximo um a cada
`max(rtt + 100 ms, 1 s)`. O rtt sai do tempo até a resposta (média móvel simples).

### 6.7 Encerramento e queda

- **Tipo 7** (12 bytes): `12 01 10 07` | u32 BE time | u32 BE usec. O SecurityWin envia duas vezes ao
  fechar. Ao receber, fechar o túnel.
- O túnel **caiu** se não chegar nenhum pacote do par por **10 s**. Com os batimentos, isso só
  acontece se a rede cair.

O socket do túnel também pode continuar recebendo hello 2000 depois que o túnel subiu: responda com
2001 como no §5.2.

---

## 7. Canais (quadros dentro do vdt)

O fluxo de bytes do vdt (nos dois sentidos) é uma sequência de quadros. Um quadro pode atravessar
vários pacotes vdt, e um pacote pode conter vários quadros.

| Off | Tipo | Valor |
|---|---|---|
| 0 | u16 **LE** | canal (id da conexão; `0xFFFF` = controle) |
| 2 | u16 **LE** | tipo (0 = dados; controle: `0xFF01`, `0xFF02`) |
| 4 | u32 **LE** | tamanho do corpo |
| 8 | | corpo |

- **Abrir canal**: o cliente escolhe um id (1, 2, 3…; nunca 0 nem `0xFFFF`) e envia canal `0xFFFF`,
  tipo `0xFF01`, corpo de 24 bytes:

  | Off | Tipo | Valor |
  |---|---|---|
  | 0 | u16 **BE** | id do canal |
  | 2 | str[20] | `"127.0.0.1"` |
  | 16 | u16 **BE** | porta de destino no gravador (554) |

  O gravador não responde: os dados já podem seguir logo depois.
- **Dados**: canal = id, tipo 0, corpo = bytes da conexão TCP. O gravador responde no mesmo canal.
- **Fechar**: canal `0xFFFF`, tipo `0xFF02`, corpo de 24 bytes com o id em u16 **BE** no offset 0 (o
  resto zerado). Vale nos dois sentidos: se o gravador mandar, fechar a conexão local daquele id.
- Quadro para um canal desconhecido: descartar.

Exemplo, abrindo o canal 1 para a porta 554 (32 bytes de dados vdt):

```
ff ff 01 ff 18 00 00 00   00 01 31 32 37 2e 30 2e 30 2e 31 00 .. (zeros até 20 bytes) .. 02 2a
```

---

## 8. Tempos e limites usados

| O quê | Valor |
|---|---|
| Espera por resposta do servidor (5001, 1000, 1012, 1101, 1004) | 1,5 s, até 3 tentativas |
| Batimento do registro (1012) | intervalo da 1013 (25 s) |
| Registro dado como perdido | ~3 intervalos sem 1013 |
| Espera pelo 1004 do gravador | 8 s |
| Hello | a cada 500 ms, até 20 rodadas |
| Relógio do vdt | 20 ms |
| Batimento vdt | a cada ~5 s |
| Queda do túnel | 10 s sem nada do par |
| Conexão TCP na porta UPnP | 5 s |

## 9. Dicas de implementação

- **Windows:** desligue o `SIO_UDP_CONNRESET` nos sockets UDP. Sem isso, um ICMP "porta
  inacessível" (comum durante o furo de NAT) faz o próximo `recvfrom` falhar com o erro 10054.
- Use **um socket principal** (descoberta e registro, mantido enquanto o app roda) e **um socket por
  túnel**. O 1004 do gravador chega no principal; o resto chega no do túnel.
- Um túnel por gravador basta: todas as conexões locais (vários canais de câmera) viram canais do
  mesmo vdt. No teste, 5 streams secundários simultâneos funcionaram sem problema.
- Entregue os dados recebidos em ordem e **fora** de qualquer trava do vdt, para não travar a
  recepção se a conexão local demorar.
- Nunca registre `svrkey`, `passwd` nem o MD5 dela.

## 10. O que a DLL tem e não foi implementado

| Recurso | Observação |
|---|---|
| Relay (servidor intermediário) | Mensagens `0xBB9`–`0xBBB` com o servidor de relay, cujo IP e porta vêm no 1004 do gravador (`0x14C`/`0x15C`). Usado quando os dois lados têm NAT simétrico e o hello nunca passa. Não foi necessário nos testes; o formato não foi levantado. |
| IPv6 | Campos de IPv6 das mensagens sempre zerados. |
| Testes de MTU próprios | Só respondemos aos do gravador (§6.4). |
| Outras mensagens da DLL | A DLL tem mais coisas (detecção do tipo de NAT, relatórios ao servidor, um transporte antigo para aparelhos de versão mais velha). Nada disso foi preciso para um gravador atual (versão 121), e o formato não foi documentado. |

Se um port precisar de algum desses, o caminho é o mesmo usado aqui: capturar o tráfego do app oficial
(SIM Next) ou da DLL num caso que use o recurso e comparar com este documento.

## 11. Onde está no código

| Arquivo | Parte |
|---|---|
| `src/P2p/P2pWire.cs` | TEA (§2.1), leitura/escrita de campos, MD5, uuid |
| `src/P2p/P2pCloud.cs` | §3 (descoberta, registro, UPnP, montagem do 1004) |
| `src/P2p/P2pLink.cs` | §5 (furo de NAT) e §7 (canais) |
| `src/P2p/VdtStream.cs` | §6 (vdt) |
| `src/P2pTunnel.cs` | §1 e §4 (porta local, escolha do caminho, CONNECT) |
