# Gera src/native/p2p.key (servidor + chaves do cliente Intelbras para o tipo "Intelbras P2P")
# a partir dos Secrets do GitHub Actions P2P_SVRADDR/PORT/SVRKEY/PASSWD.
# O tunel P2P e implementado no proprio app (src/P2p); so esses valores ficam fora do repositorio.
# Se os Secrets nao estiverem definidos (ex.: PR de fork), nao faz nada: o app compila sem o tipo P2P.
param([string]$NativeDir = "src/native")

$ErrorActionPreference = "Stop"
$svrkey = $env:P2P_SVRKEY
$passwd = $env:P2P_PASSWD
if ([string]::IsNullOrEmpty($svrkey) -or [string]::IsNullOrEmpty($passwd)) {
    Write-Host "Secrets P2P ausentes; pulando (build sem o tipo Intelbras P2P)."
    exit 0
}

New-Item -ItemType Directory -Force $NativeDir | Out-Null

$svrport = $env:P2P_SVRPORT; if ([string]::IsNullOrEmpty($svrport)) { $svrport = "1250" }
$svraddr = $env:P2P_SVRADDR; if ([string]::IsNullOrEmpty($svraddr)) { $svraddr = "intelbrasp2p.com.br" }
$key = @("svraddr=$svraddr", "svrport=$svrport", "svrkey=$svrkey", "passwd=$passwd") -join "`n"
[IO.File]::WriteAllText((Join-Path $NativeDir "p2p.key"), $key + "`n", (New-Object Text.UTF8Encoding($false)))
Write-Host "p2p.key gerado."
