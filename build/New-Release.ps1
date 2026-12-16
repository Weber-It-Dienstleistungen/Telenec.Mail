param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version,

    [ValidateSet("test", "win")]
    [string]$Channel = "test"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "Telenec.Mail.App\Telenec.Mail.App.csproj"
$metadata = Join-Path $PSScriptRoot "azure-signing.json"
$output = Join-Path $root "artifacts\release-candidates\$Channel\$Version"
$publish = Join-Path $output "publish"
$releases = Join-Path $output "releases"
$verify = Join-Path $output "verify"

if ($Channel -eq "win" -and $Version.Contains("-")) {
    throw "Prerelease versions must use the test channel."
}

if (Test-Path $output) {
    throw "Release directory already exists: $output"
}

if (!(Test-Path $metadata)) {
    throw "Azure signing configuration not found."
}

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName "x64\signtool.exe" } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1

if (!$signtool) {
    throw "x64 SignTool not found."
}

function Verify-SignedFile([string]$Path) {
    & $signtool verify /pa /v /tw $Path

    if ($LASTEXITCODE -ne 0) {
        throw "Signature verification failed: $Path"
    }

    $signature = Get-AuthenticodeSignature -FilePath $Path

    if ($signature.Status -ne "Valid" -or !$signature.TimeStamperCertificate) {
        throw "Invalid signature or missing timestamp: $Path"
    }

    $publisher = $signature.SignerCertificate.GetNameInfo(
        [System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName,
        $false
    )

    if ($publisher -ne "Telenec Telekommunikation Neustadt GmbH") {
        throw "Unexpected publisher: $publisher"
    }
}

Write-Host "Building Telenec Mail $Version..." -ForegroundColor Cyan

dotnet publish $project -c Release -r win-x64 --self-contained true "-p:Version=$Version" -p:PublishSingleFile=false -o $publish

if ($LASTEXITCODE -ne 0) {
    throw "Build failed."
}

Write-Host "Packaging and signing..." -ForegroundColor Cyan

dotnet vpk pack --packId Telenec.Mail --packVersion $Version --packDir $publish --mainExe Telenec.Mail.App.exe --channel $Channel --outputDir $releases --azureTrustedSignFile $metadata

if ($LASTEXITCODE -ne 0) {
    throw "Packaging or signing failed."
}

$setup = @(Get-ChildItem $releases -Filter "*-Setup.exe" -File)
$package = @(Get-ChildItem $releases -Filter "*-full.nupkg" -File)

if ($setup.Count -ne 1 -or $package.Count -ne 1) {
    throw "Expected release artifacts not found."
}

Verify-SignedFile $setup[0].FullName

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($package[0].FullName, $verify)

Verify-SignedFile (Join-Path $verify "lib\app\Telenec.Mail.App.exe")
Verify-SignedFile (Join-Path $verify "lib\app\Telenec.Mail.App.dll")

Write-Host "RELEASE SUCCESSFULLY BUILT, SIGNED AND VERIFIED" -ForegroundColor Green
Write-Host "Release directory: $releases"