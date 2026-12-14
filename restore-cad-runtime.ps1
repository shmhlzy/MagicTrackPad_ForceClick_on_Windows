param([Parameter(Mandatory = $true)][string]$ObjectDirectory)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$cache = Join-Path $ObjectDirectory 'cad-runtime'
$packages = @(
    @('ACadSharp', '3.8.67', 'net48', 'C4D64485ED78044338C0A92766735719FBDD13B345C7E4B4C5FE302D593653BD'),
    @('System.Memory', '4.6.3', 'net462', '26078AEB758C9AE985E8BF851F973026061DA6A5EB4837204D0C2D2204C72955'),
    @('System.Buffers', '4.6.1', 'net462', 'B00451E91D016FBEC091AD1E361F3A7015E1D91D4047F7E48A74455B2A673D79'),
    @('System.Numerics.Vectors', '4.6.1', 'net462', '2BC500A86DCB02F2032D6D877F9E2D6E9E4A79080E57239B4198679D4031F2C7'),
    @('System.Runtime.CompilerServices.Unsafe', '6.1.2', 'net462', '5F6A7F53AF3465F92BEB6DA873EBE0E496206C313313B98BADEE4355A6B25937')
)
[void][IO.Directory]::CreateDirectory($cache)
foreach ($package in $packages) {
    $name, $version, $framework, $hash = $package
    $id = $name.ToLowerInvariant()
    $filename = "$id.$version.nupkg"
    $archive = Join-Path $cache $filename
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $download = Join-Path $cache ($filename + '.' + [Guid]::NewGuid().ToString('N') + '.partial')
        try {
            if ($PSVersionTable.PSVersion.Major -le 5) { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 }
            Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/$id/$version/$filename" -OutFile $download
            if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -cne $hash) {
                throw "CAD dependency package hash mismatch for $filename"
            }
            Move-Item -LiteralPath $download -Destination $archive
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        }
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $hash) {
        throw "CAD dependency package hash mismatch for $archive"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry("lib/$framework/$name.dll")
        if ($null -eq $entry) { throw "CAD runtime DLL missing from $filename" }
        $dll = Join-Path $cache "$name.dll"
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dll, $true)
        Write-Output $dll
    } finally { $zip.Dispose() }
}
