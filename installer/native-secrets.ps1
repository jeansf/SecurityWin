# Materializa os arquivos proprietarios do tipo "Intelbras P2P" a partir de Secrets do GitHub Actions:
#   - src/native/p2p.key   (servidor + chaves do tunel), a partir dos Secrets P2P_SVRADDR/PORT/SVRKEY/PASSWD
#   - src/native/libt2u.dll (decifrada de src/native/libt2u.dll.enc com o Secret P2P_DLL_PASSWORD)
# Se os Secrets nao estiverem definidos (ex.: PR de fork), nao faz nada: o app compila sem o tipo P2P.
# Formato do .enc: [16 bytes salt][16 bytes IV][ciphertext] — AES-256-CBC, chave via PBKDF2-SHA256 (100k).
param([string]$NativeDir = "src/native")

$ErrorActionPreference = "Stop"
$pass = $env:P2P_DLL_PASSWORD
$svrkey = $env:P2P_SVRKEY
if ([string]::IsNullOrEmpty($pass) -or [string]::IsNullOrEmpty($svrkey)) {
    Write-Host "Secrets P2P ausentes; pulando (build sem o tipo Intelbras P2P)."
    exit 0
}

New-Item -ItemType Directory -Force $NativeDir | Out-Null

# p2p.key
$svrport = $env:P2P_SVRPORT; if ([string]::IsNullOrEmpty($svrport)) { $svrport = "1250" }
$svraddr = $env:P2P_SVRADDR; if ([string]::IsNullOrEmpty($svraddr)) { $svraddr = "intelbrasp2p.com.br" }
$key = @("svraddr=$svraddr", "svrport=$svrport", "svrkey=$svrkey", "passwd=$($env:P2P_PASSWD)") -join "`n"
[IO.File]::WriteAllText((Join-Path $NativeDir "p2p.key"), $key + "`n", (New-Object Text.UTF8Encoding($false)))
Write-Host "p2p.key gerado."

# libt2u.dll <- libt2u.dll.enc
$enc = Join-Path $NativeDir "libt2u.dll.enc"
if (Test-Path $enc) {
    $blob = [IO.File]::ReadAllBytes($enc)
    $salt = $blob[0..15]; $iv = $blob[16..31]; $ct = $blob[32..($blob.Length - 1)]
    $kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($pass, [byte[]]$salt, 100000, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $aes = [Security.Cryptography.Aes]::Create(); $aes.KeySize = 256; $aes.Key = $kdf.GetBytes(32); $aes.IV = [byte[]]$iv
    $dll = $aes.CreateDecryptor().TransformFinalBlock([byte[]]$ct, 0, $ct.Length)
    [IO.File]::WriteAllBytes((Join-Path $NativeDir "libt2u.dll"), $dll)
    Write-Host "libt2u.dll decifrada ($($dll.Length) bytes)."
} else {
    Write-Host "libt2u.dll.enc nao encontrada; o tipo P2P ficara indisponivel."
}
