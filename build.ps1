param(
    [string] $Destination = (Join-Path $PSScriptRoot 'dist'),
    [switch] $UseVsce,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]*$')][string] $PublisherId
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$fx = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $fx 'csc.exe'
$refs = @('/nologo', '/optimize+', '/target:exe', '/codepage:65001', '/r:System.Web.Extensions.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    "/r:$fx\WPF\UIAutomationClient.dll", "/r:$fx\WPF\UIAutomationTypes.dll", "/r:$fx\WPF\WindowsBase.dll")
$dest = [System.IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Push-Location $PSScriptRoot
try {
    & node --test hosts.test.js extension.test.js
    if ($LASTEXITCODE -ne 0) { throw 'Node tests failed' }
    & $compiler @refs "/out:$dest\Overlay.exe" Overlay.cs
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    & $compiler @refs '/main:SmokeTest' "/out:$dest\SmokeTest.exe" Overlay.cs Overlay.test.cs
    if ($LASTEXITCODE -ne 0) { throw 'UI test build failed' }
    & "$dest\SmokeTest.exe"
    if ($LASTEXITCODE -ne 0) { throw 'UI tests failed' }

    function Write-ZipText([IO.Compression.ZipArchive]$Zip, [string]$Name, [string]$Text) {
        $writer = [IO.StreamWriter]::new($Zip.CreateEntry($Name).Open(), [Text.UTF8Encoding]::new($false))
        try { $writer.Write($Text) } finally { $writer.Dispose() }
    }
    function Add-ZipFile([IO.Compression.ZipArchive]$Zip, [string]$Name, [string]$Source) {
        $fullPath = (Resolve-Path -LiteralPath $Source).Path
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($Zip, $fullPath, $Name) | Out-Null
    }
    $package = Get-Content -Raw -Encoding UTF8 -LiteralPath 'package.json' | ConvertFrom-Json
    if ($PublisherId) { $package.publisher = $PublisherId }
    $pkgText = $package | ConvertTo-Json -Depth 30
    $display = [System.Security.SecurityElement]::Escape($package.displayName)
    $description = [System.Security.SecurityElement]::Escape($package.description)
    $manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Language="en-US" Id="$($package.name)" Version="$($package.version)" Publisher="$($package.publisher)" TargetPlatform="win32-x64" />
    <DisplayName>$display</DisplayName>
    <Description xml:space="preserve">$description</Description>
    <Tags>ssh,remote,windows</Tags>
    <Categories>Other</Categories>
    <GalleryFlags>Public Preview</GalleryFlags>
    <Properties>
      <Property Id="Microsoft.VisualStudio.Code.Engine" Value="$($package.engines.vscode)" />
      <Property Id="Microsoft.VisualStudio.Code.ExtensionKind" Value="ui" />
      <Property Id="Microsoft.VisualStudio.Code.ExtensionDependencies" Value="" />
      <Property Id="Microsoft.VisualStudio.Code.ExtensionPack" Value="" />
      <Property Id="Microsoft.VisualStudio.Code.ExecutesCode" Value="true" />
      <Property Id="Microsoft.VisualStudio.Code.PreRelease" Value="true" />
      <Property Id="Microsoft.VisualStudio.Services.Links.Source" Value="https://github.com/SDUM-Liu/ssh-row-status.git" />
      <Property Id="Microsoft.VisualStudio.Services.Links.GitHub" Value="https://github.com/SDUM-Liu/ssh-row-status" />
      <Property Id="Microsoft.VisualStudio.Services.Links.Support" Value="https://github.com/SDUM-Liu/ssh-row-status/issues" />
      <Property Id="Microsoft.VisualStudio.Services.Content.Pricing" Value="Free" />
      <Property Id="Microsoft.VisualStudio.Services.GitHubFlavoredMarkdown" Value="true" />
    </Properties>
    <License>extension/LICENSE.txt</License>
  </Metadata>
  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code" /></Installation>
  <Dependencies />
  <Assets>
    <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" />
    <Asset Type="Microsoft.VisualStudio.Services.Content.Details" Path="extension/README.md" Addressable="true" />
    <Asset Type="Microsoft.VisualStudio.Services.Content.License" Path="extension/LICENSE.txt" Addressable="true" />
    <Asset Type="Microsoft.VisualStudio.Services.Content.Changelog" Path="extension/CHANGELOG.md" Addressable="true" />
  </Assets>
</PackageManifest>
"@
    $types = @'
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="json" ContentType="application/json"/>
  <Default Extension="js" ContentType="application/javascript"/>
  <Default Extension="exe" ContentType="application/octet-stream"/>
  <Default Extension="md" ContentType="text/markdown"/>
  <Default Extension="txt" ContentType="text/plain"/>
  <Default Extension="vsixmanifest" ContentType="text/xml"/>
</Types>
'@
    $stem = "$($package.name)-$($package.version)"
    $vsix = Join-Path $dest "$stem.vsix"
    $release = Join-Path $dest "$stem-windows.zip"
    $files = @('extension.js','hosts.js','README.md','LICENSE.txt','CHANGELOG.md')
    foreach ($generated in @($vsix, $release)) {
        if (Test-Path -LiteralPath $generated) { Remove-Item -LiteralPath $generated }
    }
    if ($UseVsce) {
        $stage = Join-Path $dest ('stage-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        foreach ($file in $files) { Copy-Item -LiteralPath $file -Destination $stage }
        Copy-Item -LiteralPath "$dest\Overlay.exe" -Destination $stage
        [IO.File]::WriteAllText((Join-Path $stage 'package.json'), $pkgText, [Text.UTF8Encoding]::new($false))
        Push-Location $stage
        try {
            & vsce.cmd package --no-dependencies --target win32-x64 --pre-release --out $vsix
            if ($LASTEXITCODE -ne 0) { throw 'vsce packaging failed' }
        } finally { Pop-Location }
    } else {
        $z = [IO.Compression.ZipFile]::Open($vsix, 'Create')
        try {
            Write-ZipText $z 'extension.vsixmanifest' $manifest
            Write-ZipText $z '[Content_Types].xml' $types
            Write-ZipText $z 'extension/package.json' $pkgText
            foreach ($file in $files) { Add-ZipFile $z "extension/$file" $file }
            Add-ZipFile $z 'extension/Overlay.exe' "$dest\Overlay.exe"
        } finally { $z.Dispose() }
    }
    $check = [IO.Compression.ZipFile]::OpenRead($vsix)
    try {
        foreach ($required in @('extension/Overlay.exe','extension/extension.js','extension/hosts.js','extension/package.json','extension.vsixmanifest')) {
            if (!$check.GetEntry($required)) { throw "VSIX missing $required" }
        }
    } finally { $check.Dispose() }
    $z = [IO.Compression.ZipFile]::Open($release, 'Create')
    try {
        Add-ZipFile $z "$stem.vsix" $vsix
        Add-ZipFile $z 'README.md' 'README.md'
        foreach ($file in $files + @('package.json','.gitignore','Overlay.cs','build.ps1','hosts.test.js','extension.test.js','Overlay.test.cs')) {
            Add-ZipFile $z "source/$file" $file
        }
    } finally { $z.Dispose() }
    Write-Output $release
} finally { Pop-Location }
