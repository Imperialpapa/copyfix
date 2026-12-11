# Build copyfix (command line) and copyfix-gui (window).
#   .\build.ps1              -> small exes that need the .NET 9 Desktop Runtime        (out\)
#   .\build.ps1 -Standalone  -> one exe each with the runtime included, runs anywhere  (out-standalone\)
param([switch]$Standalone)

$root = $PSScriptRoot
$env:DOTNET_NOLOGO = '1'

function Publish([string]$project, [string[]]$extra) {
    $out = if ($Standalone) { "$root\out-standalone" } else { "$root\out" }
    dotnet publish $project -c Release -o $out --nologo -v q @extra
    if ($LASTEXITCODE -ne 0) { throw "build failed: $project" }
}

if ($Standalone) {
    # The command line tool is trimmed (unused runtime code removed). Windows Forms does not support trimming.
    $common = @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true')
    Publish "$root\copyfix.csproj" ($common + '-p:PublishTrimmed=true')
    Publish "$root\gui\copyfix-gui.csproj" ($common + '-p:IncludeNativeLibrariesForSelfExtract=true')
} else {
    Publish "$root\copyfix.csproj" @()
    Publish "$root\gui\copyfix-gui.csproj" @()
}

$dir = if ($Standalone) { "$root\out-standalone" } else { "$root\out" }
Get-ChildItem $dir -Filter *.exe | ForEach-Object { '{0,-18} {1,8:n1} MB' -f $_.Name, ($_.Length / 1MB) }
