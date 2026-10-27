$ErrorActionPreference = 'Stop'
$config = Get-Content (Join-Path $PSScriptRoot 'release.json') -Raw | ConvertFrom-Json
if (-not $env:NUGET_API_KEY) { throw 'NUGET_API_KEY is required.' }

# Verify every replacement before unlisting any legacy version.
foreach ($packageId in $config.packageIds) {
    $id = ([string]$packageId).ToLowerInvariant()
    $uri = "https://api.nuget.org/v3-flatcontainer/$id/0.1.4/$id.0.1.4.nupkg"
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString() + '.nupkg')
    try {
        Invoke-WebRequest -Uri $uri -OutFile $temp
        $zip = [System.IO.Compression.ZipFile]::OpenRead($temp)
        try {
            $entry = $zip.GetEntry('LICENSE')
            if (-not $entry) { throw "$packageId 0.1.4 does not contain LICENSE." }
            $reader = [System.IO.StreamReader]::new($entry.Open())
            try { $license = $reader.ReadToEnd() } finally { $reader.Dispose() }
            if ($license -notmatch 'SemanticKnowledge.NET Source-Available License') {
                throw "$packageId 0.1.4 contains the wrong license."
            }
        }
        finally { $zip.Dispose() }
    }
    finally { Remove-Item $temp -Force -ErrorAction SilentlyContinue }
}

foreach ($packageId in $config.packageIds) {
    foreach ($version in @('0.1.0', '0.1.1', '0.1.2', '0.1.3')) {
        dotnet nuget delete $packageId $version --api-key $env:NUGET_API_KEY --source https://api.nuget.org/v3/index.json --non-interactive
        if ($LASTEXITCODE -ne 0) { throw "Unable to unlist $packageId $version. Check the publisher credential's unlist permission." }
    }
}
