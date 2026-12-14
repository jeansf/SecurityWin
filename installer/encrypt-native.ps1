# Cifra a libt2u.dll para versionar com seguranca (src/native/libt2u.dll.enc).
# Use quando a DLL mudar. A mesma senha vai no Secret P2P_DLL_PASSWORD do GitHub Actions.
#   ./installer/encrypt-native.ps1 -Password "<senha forte>"
# Formato: [16 bytes salt][16 bytes IV][ciphertext] — AES-256-CBC, chave via PBKDF2-SHA256 (100k).
param(
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$Dll = "src/native/libt2u.dll",
    [string]$Out = "src/native/libt2u.dll.enc"
)

$ErrorActionPreference = "Stop"
$data = [IO.File]::ReadAllBytes($Dll)
$salt = New-Object byte[] 16
$rng = [Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($salt)
$kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($Password, $salt, 100000, [Security.Cryptography.HashAlgorithmName]::SHA256)
$aes = [Security.Cryptography.Aes]::Create(); $aes.KeySize = 256; $aes.Key = $kdf.GetBytes(32); $aes.GenerateIV()
$ct = $aes.CreateEncryptor().TransformFinalBlock($data, 0, $data.Length)
[IO.File]::WriteAllBytes($Out, $salt + $aes.IV + $ct)
Write-Host "Gerado $Out ($($data.Length) bytes -> $((Get-Item $Out).Length) bytes)."
