param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Wix,
    [Parameter(Mandatory)][string]$Output,
    # The phone panel app (rigbeat-panel.apk with its .version file beside it) and Android platform-tools (adb).
    [Parameter(Mandatory)][string]$PanelDir,
    [Parameter(Mandatory)][string]$PlatformTools
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path "$PSScriptRoot/../..").Path
$wixExe = (Resolve-Path -LiteralPath $Wix).Path
$outputDir = [IO.Path]::GetFullPath($Output)
$assets = Join-Path $outputDir 'setup-assets'
$publish = Join-Path $outputDir 'publish'
New-Item -ItemType Directory -Path $assets -Force | Out-Null

# Keep the custom Setup and the direct MSI on the same notice and MIT license text.
$noticeText = Join-Path $assets 'INSTALL-NOTICE.txt'
$notice = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'INSTALL-NOTICE.txt') -Raw).TrimEnd() +
    "`r`n`r`n" + (Get-Content -LiteralPath (Join-Path $source 'LICENSE') -Raw).TrimEnd()
Set-Content -LiteralPath $noticeText -Value $notice -Encoding ascii
# The MSI license page shows a formatted version of the same text: reflowed paragraphs with headings.
# Windows Installer cannot open links from that box, so the dialog offers real links beside it.
function ConvertTo-Rtf([string]$Text) {
    function Esc([string]$t) {
        $sb = New-Object Text.StringBuilder
        foreach ($ch in $t.ToCharArray()) {
            if ($ch -eq '\' -or $ch -eq '{' -or $ch -eq '}') { [void]$sb.Append('\').Append($ch) }
            elseif ([int]$ch -gt 126) { [void]$sb.Append('\u' + [int]$ch + '?') }
            else { [void]$sb.Append($ch) }
        }
        $sb.ToString()
    }
    $text = $Text
    $paragraphs = ($text -replace "`r`n", "`n") -split "`n\s*`n" | Where-Object { $_.Trim() }
    $out = New-Object Text.StringBuilder
    [void]$out.Append('{\rtf1\ansi\deff0{\fonttbl{\f0\fswiss Segoe UI;}}{\colortbl;\red21\green37\blue34;\red11\green112\blue86;\red86\green104\blue99;}\viewkind4\uc1 ')
    $first = $true; $license = $false
    foreach ($paragraph in $paragraphs) {
        $lines = @($paragraph.Trim() -split "`n" | ForEach-Object { $_.Trim() })
        if ($first) {
            [void]$out.Append('\pard\sa200\cf1\b\fs30 ' + (Esc ($lines -join ' ')) + '\b0\par'); $first = $false; continue
        }
        # A short first line without a full stop is a section heading, even when its text follows directly.
        if ((-not $license) -and $lines[0].Length -lt 50 -and -not $lines[0].EndsWith('.')) {
            if ($lines[0] -eq 'CPUSTATS MIT License') { $license = $true }
            [void]$out.Append('\pard\sb200\sa80\keepn\cf2\b\fs23 ' + (Esc $lines[0]) + '\b0\par')
            $lines = @($lines | Select-Object -Skip 1)
            if (-not $lines) { continue }
        }
        $flow = Esc (($lines -join ' ').Replace('the SDK terms are at https://developer.android.com/studio/terms', 'the SDK terms are linked below this box'))
        if ($license) { [void]$out.Append('\pard\sa100\sl264\slmult1\cf3\fs18 ' + $flow + '\par') }
        else { [void]$out.Append('\pard\sa120\sl276\slmult1\cf1\fs20 ' + $flow + '\par') }
    }
    [void]$out.Append('}')
    $out.ToString()
}
Set-Content -LiteralPath (Join-Path $assets 'INSTALL-NOTICE.rtf') -Value (ConvertTo-Rtf $notice) -Encoding ascii

& (Join-Path $PSScriptRoot 'New-InstallerArt.ps1') -Output $assets -Brand (Join-Path $source 'CPUSTATS/Assets/Brand')

$phoneAssets = Join-Path $assets 'phone'
$toolAssets = Join-Path $assets 'platform-tools'
New-Item -ItemType Directory -Path $phoneAssets, $toolAssets -Force | Out-Null
foreach ($name in 'rigbeat-panel.apk', 'rigbeat-panel.apk.version') {
    Copy-Item -LiteralPath (Join-Path $PanelDir $name) -Destination $phoneAssets -Force
}
foreach ($name in 'adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'NOTICE.txt') {
    Copy-Item -LiteralPath (Join-Path $PlatformTools $name) -Destination $toolAssets -Force
}

$brand = Join-Path $source 'CPUSTATS/Assets/Brand'
$driver = Join-Path $assets 'PawnIO_setup.exe'
$driverHash = '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032'
if (-not (Test-Path -LiteralPath $driver)) {
    Invoke-WebRequest 'https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe' -OutFile $driver
}
if ((Get-FileHash -LiteralPath $driver).Hash -ne $driverHash) {
    throw 'The PawnIO installer checksum does not match the pinned release.'
}
$module = Join-Path $source 'CPUSTATS/Windows/IntelMCHBAR.bin'
if (-not (Test-Path -LiteralPath $module)) {
    & (Join-Path $source 'CPUSTATS/Windows/Get-IntelMchbar.ps1')
}
if ((Get-FileHash -LiteralPath $module).Hash -ne '3F82B832D99B4AAC37D2A20FDB7C9BAA2A3BC0488612C9019C9484EB0E8A6EAE') {
    throw 'The Intel temperature module checksum does not match the pinned release.'
}

$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$driverHelper = Join-Path $assets 'InstallDriver.exe'
& $csc /nologo /target:winexe /platform:x64 "/out:$driverHelper" (Join-Path $PSScriptRoot 'InstallDriver.cs')
if ($LASTEXITCODE -ne 0) { throw 'Could not compile the sensor driver installer.' }

dotnet publish "$source/CPUSTATS/CPUSTATS.csproj" -c Release -r win-x64 --self-contained true "-p:Version=$Version" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Could not publish CPUSTATS.' }
Copy-Item -LiteralPath (Join-Path $publish 'CPUSTATS.exe') -Destination (Join-Path $assets 'CPUSTATS.SensorService.exe')

$msi = Join-Path $assets 'CPUSTATS.msi'
& $wixExe build -arch x64 -ext WixToolset.Util.wixext -ext WixToolset.UI.wixext -d "Version=$Version" -d "SourceRoot=$source" -d "PublishDir=$publish" -d "ArtDir=$assets" -o $msi "$PSScriptRoot/CPUSTATS.wxs" "$PSScriptRoot/UI.wxs"
if ($LASTEXITCODE -ne 0) { throw 'Could not build the Windows Installer package.' }

$versionSource = Join-Path $assets 'Version.cs'
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
$view = $database.OpenView('SELECT Value FROM Property WHERE Property = ''ProductCode''')
$view.Execute()
$productCode = $view.Fetch().StringData(1)
if ($productCode -notmatch '^\{[0-9A-Fa-f-]{36}\}$') { throw 'Could not read the MSI product code.' }
Set-Content -LiteralPath $versionSource -Encoding ascii -Value @(
    "[assembly: System.Reflection.AssemblyFileVersion(`"$Version.0`")]"
    "internal static class BuildVersion { public const string ProductCode = `"$productCode`"; }"
)
$setup = Join-Path $outputDir "CPUSTATS-v$Version-windows-x64-setup.exe"
$manifest = Join-Path $source 'CPUSTATS\Windows\elevated.manifest'
$icon = Join-Path $brand 'cpustats.ico'
$setupSources = 'Setup.cs', 'SetupWindow.cs', 'SetupLog.cs', 'SetupTheme.cs', 'WindowsInstaller.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
& $csc /nologo /target:winexe /platform:x64 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll "/win32manifest:$manifest" "/win32icon:$icon" "/resource:$msi,CPUSTATS.msi" "/resource:$noticeText,InstallNotice.txt" "/out:$setup" $setupSources $versionSource
if ($LASTEXITCODE -ne 0) { throw 'Could not compile CPUSTATS Setup.' }
# Keep the two installers and drop the publish folder and setup assets: about 300 MB of copies the next build recreates.
$msiOut = Join-Path $outputDir "CPUSTATS-v$Version-windows-x64.msi"
Copy-Item -LiteralPath $msi -Destination $msiOut -Force
# A virus scan can still hold a file for a moment, so retry and never fail the build over leftover copies.
foreach ($attempt in 1..5) {
    Remove-Item -LiteralPath $publish, $assets -Recurse -Force -ErrorAction SilentlyContinue
    if (-not ((Test-Path -LiteralPath $publish) -or (Test-Path -LiteralPath $assets))) { break }
    Start-Sleep -Seconds 2
}
Get-Item -LiteralPath $setup, $msiOut
