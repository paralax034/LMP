# Runs the real shell in Avalonia.Headless, without touching player data, caches, audio or the system clipboard.
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release', [switch]$Win32Scroll)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..')).FullName
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'LMP-shell-input-' + [Guid]::NewGuid().ToString('N')
$scratch = [IO.Path]::Combine($temp, $name)
[IO.Directory]::CreateDirectory($scratch) | Out-Null
$previous = $env:CustomAfterMicrosoftCommonTargets
try {
    # The stock headless runner isolates SQLite only. Redirect both storage roots only in the isolated smoke build, before any services start.
    $source = [IO.File]::ReadAllText((Join-Path $root 'Core\Globals.cs'))
    foreach ($pair in @{ ApplicationData = 'data'; LocalApplicationData = 'cache' }.GetEnumerator()) {
        $from = 'Environment.GetFolderPath(Environment.SpecialFolder.' + $pair.Key + ')'
        if ([regex]::Matches($source, [regex]::Escape($from)).Count -ne 1) { throw "Cannot isolate storage root: $from" }
        $dest = (Join-Path $scratch $pair.Value).Replace('"', '""')
        $source = $source.Replace($from, '@"' + $dest + '"')
    }
    [IO.File]::WriteAllText((Join-Path $scratch 'Globals.cs'), $source)
    $target = Join-Path $scratch 'Profile.targets'
    [IO.File]::WriteAllText($target, @'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)'=='LMP.Core'">
    <Compile Remove="Globals.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)Globals.cs" Link="Globals.cs" />
  </ItemGroup>
</Project>
'@)
    $env:CustomAfterMicrosoftCommonTargets = $target
    $version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Packages.props'))).Project.PropertyGroup.AvaloniaVersion
    $project = [Security.SecurityElement]::Escape((Join-Path $root 'LMP.csproj'))
    $test = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Program.cs'))
    $searchTest = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'SearchSwitchSmoke.cs'))
    $nativeTest = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Win32ScrollSmoke.cs'))
    $fixture = Join-Path $scratch 'ShellInput.csproj'
    [IO.File]::WriteAllText($fixture, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>LMP.Tests</AssemblyName>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup><Compile Include="$test" /><Compile Include="$searchTest" /><Compile Include="$nativeTest" /><ProjectReference Include="$project" />
    <PackageReference Include="Avalonia.Headless" Version="$version" /></ItemGroup>
</Project>
"@)
    $arguments = @($scratch)
    if ($Win32Scroll) { $arguments += '--win32-scroll' }
    & dotnet run --project $fixture -c $Configuration --artifacts-path (Join-Path $scratch 'build') -- @arguments
    if ($LASTEXITCODE -ne 0) { throw "Shell input probe failed ($LASTEXITCODE)." }
}
finally {
    $env:CustomAfterMicrosoftCommonTargets = $previous
    $dir = Get-Item -LiteralPath $scratch
    if ($dir.Name -eq $name -and $dir.Parent.FullName.TrimEnd('\') -eq $temp.TrimEnd('\') -and
        -not ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
