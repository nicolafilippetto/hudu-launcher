#Requires -Version 7.4
<#
.SYNOPSIS
    Converte le esportazioni CSV di Royal TS in un file .hlconn da importare in Hudu Launcher.

.DESCRIPTION
    Legge tutti i file .csv di una cartella (connessioni RDP, connessioni terminale SSH/Telnet e
    oggetti credenziale, riconosciuti dalle intestazioni) e crea un file .hlconn cifrato con una
    frase che lo script chiede. In Hudu Launcher: menu ⋯ del pannello delle connessioni, Importa,
    con la stessa frase. Le connessioni finiscono in una cartella nuova "Importate <data>", con le sottocartelle di
    Royal TS; quelle già presenti non vengono toccate.

    Credenziali: se la riga ha nome utente e password li usa; se fa riferimento a un oggetto
    credenziale (colonna CredentialName o CredentialId nell'esportazione) li prende dal CSV delle
    credenziali. Le opzioni RDP della singola connessione (unità, appunti, risoluzione…) non si
    portano: nel Launcher sono impostazioni generali.

    Il file .hlconn è cifrato per intero (PBKDF2-SHA256 e AES-256-GCM, lo stesso formato
    dell'esportazione del Launcher). I CSV con le password in chiaro vanno eliminati dopo
    l'importazione.

.PARAMETER Folder
    Cartella con i file CSV esportati da Royal TS.

.PARAMETER Output
    File da creare. Predefinito: royal-ts.hlconn nella cartella dei CSV.

.PARAMETER KeepDocumentFolder
    Tiene come primo livello il nome del documento di Royal TS (il primo elemento di Path).

.PARAMETER Passphrase
    Frase di cifratura (almeno 12 caratteri). Se manca, lo script la chiede due volte.

.PARAMETER Force
    Sovrascrive il file di uscita se esiste già.

.EXAMPLE
    pwsh -File .\Convert-RoyalTsCsv.ps1 -Folder C:\Temp\royal
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$Output,
    [switch]$KeepDocumentFolder,
    [securestring]$Passphrase,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Limiti e formato del Launcher (LocalConnectionExport / LocalConnectionBook).
$FormatName = 'hudu-launcher-connections-export'
$FormatVersion = 1
$Kdf = 'pbkdf2-sha256'
$Iterations = 600000
$MinPassphrase = 12
$MaxName = 120
$MaxNotes = 4000
$MaxPassword = 1024
$MaxItems = 20000
$MaxDepth = 15   # il Launcher aggiunge la cartella "Importate <data>"
$DefaultPorts = @{ Rdp = 3389; Ssh = 22; Telnet = 23 }

$warnings = [System.Collections.Generic.List[string]]::new()
function Add-Warning([string]$Text) { $warnings.Add($Text) }

function Get-Field($Row, [string[]]$Names) {
    foreach ($name in $Names) {
        $property = $Row.PSObject.Properties[$name]
        if ($property -and -not [string]::IsNullOrWhiteSpace([string]$property.Value)) {
            return ([string]$property.Value).Trim()
        }
    }
    return $null
}

function Get-Delimiter([string]$Path) {
    $header = Get-Content -LiteralPath $Path -TotalCount 1
    $counts = @{ ',' = ($header.Split(',').Count); ';' = ($header.Split(';').Count); "`t" = ($header.Split("`t").Count) }
    return ($counts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
}

function Get-Kind([string[]]$Headers) {
    $has = { param($n) $Headers -contains $n }
    if ((& $has 'RDPPort') -or (& $has 'DesktopWidth')) { return 'Rdp' }
    if (-not (& $has 'URI') -and ((& $has 'Username') -or (& $has 'UserName')) -and (& $has 'Password')) { return 'Credential' }
    if (& $has 'URI') { return 'Terminal' }
    return $null
}

# Path di Royal TS: "Documento/Connections/Cliente/Sotto" → cartelle "Cliente/Sotto".
function Get-PathParts([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return @() }
    $parts = @($Path.Split([char[]]@('/', '\'), [System.StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($parts.Count -gt 0 -and -not $KeepDocumentFolder) { $parts = @($parts | Select-Object -Skip 1) }
    elseif ($parts.Count -gt 1 -and $parts[1] -in 'Connections', 'Credentials') { $parts = @($parts[0]) + @($parts | Select-Object -Skip 2) }
    if ($parts.Count -gt 0 -and $parts[0] -in 'Connections', 'Credentials') { $parts = @($parts | Select-Object -Skip 1) }
    return @($parts | Select-Object -First $MaxDepth)
}

function Limit([string]$Text, [int]$Max) {
    if ($null -eq $Text) { return $null }
    $clean = -join ($Text.ToCharArray() | Where-Object { -not [char]::IsControl($_) -or $_ -in "`r", "`n", "`t" })
    if ($clean.Length -gt $Max) { return $clean.Substring(0, $Max) }
    return $clean
}

# Indirizzo e porta da URI ("host", "host:porta", "ssh://host:porta", "[::1]:porta").
function Split-Address([string]$Uri) {
    $text = $Uri.Trim()
    if ($text -match '^[a-zA-Z][a-zA-Z0-9+.-]*://(.+)$') { $text = $Matches[1].TrimEnd('/') }
    if ($text -match '^\[(.+)\]:(\d{1,5})$') { return @("[$($Matches[1])]", [int]$Matches[2]) }
    if ($text -match '^([^:]+):(\d{1,5})$') { return @($Matches[1], [int]$Matches[2]) }
    return @($text, $null)
}

if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "Cartella non trovata: $Folder" }
$Folder = (Resolve-Path -LiteralPath $Folder).Path
if (-not $Output) { $Output = Join-Path $Folder 'royal-ts.hlconn' }
if ((Test-Path -LiteralPath $Output) -and -not $Force) { throw "Il file $Output esiste già: usa -Force per sovrascriverlo." }

$files = @(Get-ChildItem -LiteralPath $Folder -Filter *.csv -File)
if ($files.Count -eq 0) { throw "Nessun file .csv in $Folder" }

$connectionRows = [System.Collections.Generic.List[object]]::new()
$credentials = [System.Collections.Generic.List[object]]::new()
foreach ($file in $files) {
    $rows = @(Import-Csv -LiteralPath $file.FullName -Delimiter (Get-Delimiter $file.FullName))
    if ($rows.Count -eq 0) { Add-Warning "$($file.Name): vuoto"; continue }
    $headers = @($rows[0].PSObject.Properties.Name)
    $kind = Get-Kind $headers
    switch ($kind) {
        'Credential' {
            foreach ($row in $rows) {
                $credentials.Add([pscustomobject]@{
                    Id       = Get-Field $row 'ID', 'Id', 'CredentialId'
                    Name     = Get-Field $row 'Name'
                    Username = Get-Field $row 'Username', 'UserName'
                    Password = Get-Field $row 'Password'
                    Path     = (Get-PathParts (Get-Field $row 'Path')) -join '/'
                })
            }
            Write-Host "$($file.Name): $($rows.Count) credenziali"
        }
        { $_ -in 'Rdp', 'Terminal' } {
            foreach ($row in $rows) { $connectionRows.Add([pscustomobject]@{ Kind = $kind; Row = $row; File = $file.Name }) }
            Write-Host "$($file.Name): $($rows.Count) connessioni $(if ($kind -eq 'Rdp') { 'RDP' } else { 'terminale' })"
        }
        default { Add-Warning "$($file.Name): formato non riconosciuto, saltato" }
    }
}

# Cartelle, create una volta sola per percorso (senza distinguere maiuscole).
$folders = [System.Collections.Generic.List[object]]::new()
$folderIds = @{}
function Get-FolderId([string[]]$Parts) {
    $parentId = $null
    $key = ''
    foreach ($part in $Parts) {
        $key = ($key + '/' + $part).ToLowerInvariant()
        if (-not $folderIds.ContainsKey($key)) {
            $folder = [ordered]@{ id = [guid]::NewGuid().ToString(); name = (Limit $part $MaxName) }
            if ($parentId) { $folder.parentId = $parentId }
            $folder.expanded = $true
            $folders.Add($folder)
            $folderIds[$key] = $folder.id
        }
        $parentId = $folderIds[$key]
    }
    return $parentId
}

function Find-Credential($Row, [string]$PathKey) {
    $id = Get-Field $Row 'CredentialId', 'CredentialID'
    if ($id) {
        $match = @($credentials | Where-Object { $_.Id -and $_.Id -eq $id })
        if ($match.Count -gt 0) { return $match[0] }
    }
    $name = Get-Field $Row 'CredentialName'
    if ($name) {
        $match = @($credentials | Where-Object { $_.Name -eq $name })
        if ($match.Count -gt 1) {
            $same = @($match | Where-Object { $_.Path -eq $PathKey })
            if ($same.Count -gt 0) { return $same[0] }
        }
        if ($match.Count -gt 0) { return $match[0] }
    }
    return $null
}

$connections = [System.Collections.Generic.List[object]]::new()
$passwords = [ordered]@{}
$withoutCredential = [System.Collections.Generic.List[string]]::new()
foreach ($item in $connectionRows) {
    $row = $item.Row
    $name = Limit (Get-Field $row 'Name') $MaxName
    $uri = Get-Field $row 'URI', 'Host', 'ComputerName'
    if (-not $name -or -not $uri) { Add-Warning "$($item.File): riga senza nome o indirizzo, saltata"; continue }

    $protocol = 'Rdp'
    if ($item.Kind -eq 'Terminal') {
        $type = (@(Get-Field $row 'ConnectionType', 'TerminalConnectionType', 'Protocol', 'Type') + $item.File) -join ' '
        $protocol = if ($type -match 'telnet') { 'Telnet' } else { 'Ssh' }
    }

    $address, $uriPort = Split-Address $uri
    $portText = if ($protocol -eq 'Rdp') { Get-Field $row 'RDPPort', 'Port' } else { Get-Field $row 'Port', 'SSHPort', 'TelnetPort' }
    $port = $null
    if ($portText -match '^\d{1,5}$' -and [int]$portText -ge 1 -and [int]$portText -le 65535) { $port = [int]$portText }
    elseif ($uriPort) { $port = $uriPort }
    # Senza un tipo esplicito, un terminale sulla porta 23 è Telnet.
    if ($protocol -eq 'Ssh' -and $port -eq 23 -and -not (Get-Field $row 'ConnectionType', 'TerminalConnectionType', 'Protocol', 'Type')) { $protocol = 'Telnet' }

    $parts = @(Get-PathParts (Get-Field $row 'Path'))
    $connection = [ordered]@{ id = [guid]::NewGuid().ToString(); name = $name; protocol = $protocol; address = $address }
    if ($port -and $port -ne $DefaultPorts[$protocol]) { $connection.port = $port }
    if ($parts.Count -gt 0) { $connection.folderId = Get-FolderId $parts }

    $username = Get-Field $row 'CredentialUsername', 'Username', 'UserName'
    $password = Get-Field $row 'CredentialPassword', 'Password'
    if (-not $username) {
        $credential = Find-Credential $row ($parts -join '/')
        if ($credential) { $username = $credential.Username; $password = $credential.Password }
        elseif ((Get-Field $row 'CredentialMode') -notin $null, '0') { $withoutCredential.Add("$(($parts + $name) -join '/')") }
    }
    if ($username) { $connection.username = Limit $username $MaxName }
    if ($password) {
        if ($password.Length -le $MaxPassword) { $passwords[$connection.id] = $password }
        else { Add-Warning "$name`: password troppo lunga, non importata" }
    }

    $notes = Limit (Get-Field $row 'Description') $MaxNotes
    if ($notes) { $connection.notes = $notes }
    $connections.Add($connection)
}

if ($connections.Count -eq 0) { throw 'Nessuna connessione da importare.' }
if ($connections.Count + $folders.Count + 1 -gt $MaxItems) { throw "Troppe connessioni (al massimo $MaxItems elementi)." }

if (-not $Passphrase) {
    while ($true) {
        $first = Read-Host -AsSecureString "Frase per proteggere il file (almeno $MinPassphrase caratteri)"
        $second = Read-Host -AsSecureString 'Ripeti la frase'
        $a = [System.Net.NetworkCredential]::new('', $first).Password
        $b = [System.Net.NetworkCredential]::new('', $second).Password
        if ($a -cne $b) { Write-Host 'Le due frasi sono diverse, riprova.' -ForegroundColor Yellow; continue }
        if ($a.Length -lt $MinPassphrase) { Write-Host "Servono almeno $MinPassphrase caratteri." -ForegroundColor Yellow; continue }
        $Passphrase = $first
        break
    }
}
$phrase = [System.Net.NetworkCredential]::new('', $Passphrase).Password
if ($phrase.Length -lt $MinPassphrase -or $phrase.Length -gt 1024) { throw "La frase deve avere da $MinPassphrase a 1024 caratteri." }

$payload = [ordered]@{ folders = $folders; connections = $connections; passwords = $passwords }
$plain = [System.Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 6 -Compress))
$secret = [System.Text.Encoding]::UTF8.GetBytes($phrase)
$salt = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
$nonce = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(12)
$associated = [System.Text.Encoding]::UTF8.GetBytes("$FormatName|$FormatVersion|$Kdf|$Iterations")
$cipher = [byte[]]::new($plain.Length)
$tag = [byte[]]::new(16)
$key = [System.Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2($secret, $salt, $Iterations, [System.Security.Cryptography.HashAlgorithmName]::SHA256, 32)
try {
    $aes = [System.Security.Cryptography.AesGcm]::new($key, 16)
    try { $aes.Encrypt($nonce, $plain, $cipher, $tag, $associated) } finally { $aes.Dispose() }
}
finally {
    [System.Security.Cryptography.CryptographicOperations]::ZeroMemory($key)
    [System.Security.Cryptography.CryptographicOperations]::ZeroMemory($plain)
    [System.Security.Cryptography.CryptographicOperations]::ZeroMemory($secret)
    $phrase = $null
}

$envelope = [ordered]@{
    format     = $FormatName
    version    = $FormatVersion
    encrypted  = $true
    kdf        = $Kdf
    iterations = $Iterations
    salt       = [Convert]::ToBase64String($salt)
    nonce      = [Convert]::ToBase64String($nonce)
    data       = [Convert]::ToBase64String([byte[]]($cipher + $tag))
}
[System.IO.File]::WriteAllText($Output, ($envelope | ConvertTo-Json), [System.Text.UTF8Encoding]::new($false))

Write-Host ''
Write-Host "Creato $Output" -ForegroundColor Green
Write-Host "  $($connections.Count) connessioni in $($folders.Count) cartelle, $($passwords.Count) con password"
if ($withoutCredential.Count -gt 0) {
    Write-Host "  $($withoutCredential.Count) senza credenziale (riferimento a un oggetto credenziale non trovato;" -ForegroundColor Yellow
    Write-Host '  esporta da Royal TS anche la colonna CredentialName o CredentialId):' -ForegroundColor Yellow
    $withoutCredential | Select-Object -First 20 | ForEach-Object { Write-Host "    $_" }
    if ($withoutCredential.Count -gt 20) { Write-Host "    … e altre $($withoutCredential.Count - 20)" }
}
foreach ($warning in $warnings) { Write-Host "  Attenzione: $warning" -ForegroundColor Yellow }
Write-Host ''
Write-Host 'Importa il file in Hudu Launcher (menu ⋯ delle connessioni, Importa) con la stessa frase,'
Write-Host 'poi elimina i CSV: contengono le password in chiaro.'
