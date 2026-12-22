# The trust anchor is installed by the release owner. It never comes from a feed.
Import-Module (Join-Path $PSScriptRoot 'ReleaseSecrets.psm1')
$script:anchor = Join-Path (Split-Path $PSScriptRoot -Parent) 'QuicNet.Shared/Updates/release-mldsa65.der'
function Get-ReleaseOpenSsl {
    if ($IsWindows) {
        $gitOpenSsl = Join-Path $env:ProgramFiles 'Git/usr/bin/openssl.exe'
        if (Test-Path -LiteralPath $gitOpenSsl -PathType Leaf) { return $gitOpenSsl }
    }
    return (Get-Command openssl -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
}
function Get-ReleaseMlDsaKey([string]$CdnRoot) {
    $path = $env:QUICNET_MLDSA65_SIGNING_KEY
    if (!$path) { $path = Join-Path (Split-Path (Get-DefaultReleaseSigningKeyPath)) 'release-mldsa65-private.pem' }
    if (![IO.Path]::IsPathFullyQualified($path) -or !(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw 'Falta la clave de publicación ML-DSA-65. Recupera la identidad original.'
    }
    return Resolve-PersistentReleaseSecretPath -Path $path -RepositoryRoot (Split-Path $PSScriptRoot -Parent) -CdnRoot $CdnRoot
}
function Get-ReleaseFeedName([ValidateSet('stable','beta')][string]$Channel,[switch]$Legacy) {
    $suffix = if ($Channel -eq 'beta') { '-beta' } else { '' }
    $generation = if ($Legacy) { '' } else { '-v2' }
    return "latest$generation$suffix.json"
}
function Test-ReleaseAnchor {
    if (!(Test-Path -LiteralPath $script:anchor -PathType Leaf)) { return $false }
    $public = [IO.File]::ReadAllBytes($script:anchor)
    # DER SubjectPublicKeyInfo, id-ml-dsa-65 with absent parameters.
    if ($public.Length -ne 1974 -or ![Convert]::ToHexString($public).StartsWith('308207B2300B0609608648016503040312038207A100')) { throw 'El ancla debe ser un SPKI ML-DSA-65.' }
    return $true
}
function Get-ReleaseSha384([string]$Path) {
    $result = & (Get-ReleaseOpenSsl) dgst -sha3-384 -r $Path
    if ($LASTEXITCODE -ne 0 -or $result -notmatch '^([0-9a-fA-F]{96})\s') { throw 'No se pudo calcular SHA3-384.' }
    return $Matches[1].ToLowerInvariant()
}
function Assert-ReleaseDigest([string]$Path,$Metadata) {
    if ($Metadata.sha3_384 -notmatch '^[0-9a-fA-F]{96}$' -or (Get-ReleaseSha384 $Path) -ine $Metadata.sha3_384) {
        throw 'El archivo no coincide con su SHA3-384 firmado.'
    }
}
function Invoke-ReleaseMlDsa([byte[]]$Payload,[string]$Signature,[switch]$Sign,[string]$CdnRoot) {
    if (!(Test-ReleaseAnchor)) { throw 'Falta el ancla ML-DSA-65 independiente.' }
    $work = [IO.Directory]::CreateTempSubdirectory('quicnet-manifest-')
    $message = Join-Path $work.FullName 'payload'
    $sig = Join-Path $work.FullName 'signature'
    try {
        [IO.File]::WriteAllBytes($message,$Payload)
        if ($Sign) {
            $signingKey = Get-ReleaseMlDsaKey -CdnRoot $CdnRoot
            & (Get-ReleaseOpenSsl) pkeyutl -sign -rawin -inkey $signingKey -in $message -out $sig 2>$null
            if ($LASTEXITCODE -ne 0) { throw 'Falló la firma de publicación ML-DSA-65.' }
        } else {
            [IO.File]::WriteAllBytes($sig,[Convert]::FromBase64String($Signature))
        }
        if ((Get-Item -LiteralPath $sig).Length -ne 3309) { throw 'Longitud de firma incorrecta.' }
        & (Get-ReleaseOpenSsl) pkeyutl -verify -rawin -pubin -keyform DER -inkey $script:anchor -in $message -sigfile $sig | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Firma ML-DSA-65 no válida.' }
        if ($Sign) { return [Convert]::ToBase64String([IO.File]::ReadAllBytes($sig)) }
    } finally {
        [IO.File]::Delete($message)
        [IO.File]::Delete($sig)
        $work.Delete()
    }
}
function Assert-ReleaseEnvelope([byte[]]$Payload,$Envelope,[switch]$Historical) {
    $manifest = [Text.Encoding]::UTF8.GetString($Payload) | ConvertFrom-Json
    if (!$Historical -or $manifest.PSObject.Properties['signaturePolicy'] -or $Envelope.PSObject.Properties['mlDsa65'] -or $manifest.legacyBridge) {
        if ($manifest.signaturePolicy -cne 'rsa+mldsa65-v2' -or !$Envelope.mlDsa65) { throw 'Se requiere la doble firma de publicación.' }
        Invoke-ReleaseMlDsa -Payload $Payload -Signature $Envelope.mlDsa65
    }
}
function Read-ReleaseManifest([string]$Path, [Security.Cryptography.RSA]$Rsa, [string]$Channel, [switch]$Historical) {
    if ((Get-Item -LiteralPath $Path -ErrorAction Stop).Length -gt 65536) { throw 'Manifiesto demasiado grande.' }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $envelope = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    $payload = [Convert]::FromBase64String($envelope.payload)
    if (!$Rsa.VerifyData($payload,[Convert]::FromBase64String($envelope.signature),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
        throw 'Firma RSA del manifiesto inválida.'
    }
    Assert-ReleaseEnvelope -Payload $payload -Envelope $envelope -Historical:$Historical
    $item = [Text.Encoding]::UTF8.GetString($payload) | ConvertFrom-Json
    $signedChannel = $item.channel
    if ($Historical -and !$item.PSObject.Properties['channel'] -and !$item.signaturePolicy) { $signedChannel='stable' }
    if ($item.schema -ne 1 -or $signedChannel -cne $Channel -or $item.version -notmatch '^\d+\.\d+\.\d+$' -or
        $item.build -isnot [long] -or $item.build -lt 1 -or $item.build -gt 2100000000 -or
        ($item.PSObject.Properties['legacyBridge'] -and $item.legacyBridge -isnot [bool])) { throw "Identidad de manifiesto inválida en $Path." }
    return [pscustomobject]@{ Manifest=$item; Bytes=$bytes; Hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) }
}
function Get-ReleaseFeeds([string]$CdnRoot, [string]$PublicKeyPath = (Join-Path (Split-Path $script:anchor) 'release-public.pem')) {
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem([IO.File]::ReadAllText($PublicKeyPath))
        foreach ($channel in 'stable','beta') {
            foreach ($legacy in $true,$false) {
                $name = Get-ReleaseFeedName $channel -Legacy:$legacy
                $path = Join-Path $CdnRoot $name
                if (![IO.File]::Exists($path)) { continue }
                $signed = Read-ReleaseManifest $path $rsa $channel -Historical:$legacy
                if ($legacy -and $signed.Manifest.signaturePolicy -and !$signed.Manifest.legacyBridge) {
                    throw "El manifiesto de transición en $name requiere revisión."
                }
                [pscustomobject]@{ Name=$name; Channel=$channel; Legacy=$legacy; Hash=$signed.Hash; Manifest=$signed.Manifest }
            }
        }
    } finally { $rsa.Dispose() }
}
function Test-ReleaseBridgeNeeded($Feeds,[string]$Channel) {
    $old = $Feeds | Where-Object { $_.Channel -eq $Channel -and $_.Legacy }
    $current = $Feeds | Where-Object { $_.Channel -eq $Channel -and !$_.Legacy }
    if (!$current) {
        if ($old.Manifest.legacyBridge) { throw 'Falta el manifiesto v2 de un puente ya activo. Recupera la distribución original.' }
        return $true
    }
    if (!$old.Manifest.legacyBridge -or ($current.Manifest.legacyBridge -and $old.Hash -cne $current.Hash)) {
        throw 'Activación del puente incompleta. Reanuda con publish-prepared-updates.ps1 y la distribución original.'
    }
    return $false
}
Export-ModuleMember -Function Test-ReleaseAnchor,Get-ReleaseSha384,Assert-ReleaseDigest,Invoke-ReleaseMlDsa,Assert-ReleaseEnvelope,Get-ReleaseFeedName,Get-ReleaseFeeds,Read-ReleaseManifest,Test-ReleaseBridgeNeeded,Get-ReleaseMlDsaKey,Get-ReleaseOpenSsl
