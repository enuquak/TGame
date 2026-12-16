#requires -Version 7.0
[CmdletBinding()]
param([switch]$StartupOnly)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
. (Join-Path $PSScriptRoot 'Import-ServerTypes.ps1')

function Assert-True([bool]$Condition, [string]$Message)
{
    if (!$Condition)
    {
        throw $Message
    }
}

$groupEntries = @('StartAll', 'StopAll', 'KillAll')
$entryNames = $groupEntries + ([Enum]::GetNames([TGame.ProcessType]) | ForEach-Object { 'Start' + $_ })
foreach ($name in $entryNames)
{
    Assert-True (Test-Path -LiteralPath "$root/tools/scripts/$name.bat") "缺少独立入口：$name.bat"
}

$checkout = Join-Path $root ('build/server-scripts-check/' + [guid]::NewGuid().ToString('N') + '/path with spaces')
$scripts = Join-Path $checkout 'tools/scripts'
$output = Join-Path $checkout 'build/bin/TGame.Server/debug'
$fixture = Join-Path $checkout 'code/server/app'
$null = New-Item -ItemType Directory -Path "$scripts/powershell", "$output/config", $fixture -Force
Set-Content -LiteralPath "$output/config/server.yaml" -Value 'unused: build-output-config'
Copy-Item -LiteralPath "$root/code/Directory.Build.props" -Destination "$checkout/code/Directory.Build.props"

$implementationFiles = @('Manage-Servers.ps1', 'Server-ProcessFunctions.ps1', 'Import-ServerTypes.ps1', 'New-ServerRunDirectory.ps1')
$implementationFiles += $groupEntries | ForEach-Object { $_ + '.ps1' }
foreach ($file in $implementationFiles)
{
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination "$scripts/powershell/$file"
}

foreach ($name in @($entryNames) + 'Run-ServerScript')
{
    Copy-Item -LiteralPath "$root/tools/scripts/$name.bat" -Destination "$scripts/$name.bat"
}

$sourceFiles = @(Get-ChildItem -LiteralPath "$root/code/server/engine/configuration" -Filter '*.cs')
$sourceFiles += Get-Item -LiteralPath "$root/code/server/engine/identifiers/IdText.cs", "$root/code/server/engine/ZooKeeperOptions.cs", "$root/code/server/engine/ZooKeeperPath.cs", "$root/code/server/engine/logging/ServerLogProtocol.cs", "$root/code/server/engine/logging/ServerLogLevel.cs"
foreach ($file in $sourceFiles)
{
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName)
    $destination = Join-Path $checkout $relative
    $null = New-Item -ItemType Directory -Path (Split-Path $destination) -Force
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}
Copy-Item -LiteralPath "$root/code/server/engine/TGame.Server.Engine.csproj" -Destination "$checkout/code/server/engine/TGame.Server.Engine.csproj"

$configuration = [TGame.ServerConfiguration]::new((Join-Path $root ([TGame.ServerConfiguration]::ConfigurationPath)))
$connections = [ordered]@{}
$counts = [ordered]@{}
foreach ($type in [Enum]::GetValues([TGame.ProcessType]))
{
    $connections[$type.ToString()] = @($configuration.GetDialTargets($type) | ForEach-Object { $_.ToString() })
    $counts[$type.ToString()] = 0
}
$counts[[TGame.ProcessType]::RouterSvr.ToString()] = 2
$configDir = Join-Path $checkout 'code/server/config'
$null = New-Item -ItemType Directory -Path $configDir
function Save-TestCounts
{
    $lines = @('processes:')
    foreach ($pair in $counts.GetEnumerator())
    {
        $lines += "  $($pair.Key): $($pair.Value)"
    }
    $lines += 'connections:'
    foreach ($pair in $connections.GetEnumerator())
    {
        $lines += "  $($pair.Key): [$($pair.Value -join ', ')]"
    }
    Set-Content -LiteralPath "$configDir/process.yaml" -Value $lines
}
Save-TestCounts
Set-Content -LiteralPath "$configDir/server.yaml" -Value "include: [process, ops]`nenvironment: fixture-environment`nrunDirectory: logs/custom runs"
Copy-Item -LiteralPath "$root/code/server/config/ops.yaml" -Destination "$configDir/ops.yaml"

@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>TGame.Server</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath "$fixture/TGame.Server.csproj"
foreach ($file in $sourceFiles)
{
    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $fixture $file.Name)
}
$engineProject = [xml](Get-Content -LiteralPath "$root/code/server/engine/TGame.Server.Engine.csproj" -Raw)
$yamlVersion = ($engineProject.Project.ItemGroup.PackageReference | Where-Object Include -eq 'YamlDotNet').Version
$fixtureProject = Get-Content -LiteralPath "$fixture/TGame.Server.csproj" -Raw
$fixtureProject.Replace('</Project>', "<ItemGroup><PackageReference Include=`"YamlDotNet`" Version=`"$yamlVersion`" /></ItemGroup></Project>") | Set-Content -LiteralPath "$fixture/TGame.Server.csproj"
@'
using System.Diagnostics;
using System.Text.Json;
using TGame;

if (args.Length != 2)
{
    throw new Exception("The server must receive its process type and channel.");
}
var runDir = Environment.GetEnvironmentVariable(EngineEnvironment.RunDirectory)!;
using var process = Process.GetCurrentProcess();
var key = ServerRunFiles.ProcessKey(process.Id, process.StartTime.ToUniversalTime().Ticks);
var instance = ServerProcess.Parse(args[0], args[1]);
ServerRunFiles.WriteInstanceName(runDir, key, instance.Name);
var config = Environment.GetEnvironmentVariable(EngineEnvironment.Config)!;
var configuration = new ServerConfiguration(config);
var startup = Path.Combine(runDir, process.Id + ".started.json");
File.WriteAllText(startup + ".tmp", JsonSerializer.Serialize(new
{
    instance.Name,
    Environment = configuration.Environment,
    ConfigurationPath = config,
    Minimums = Enum.GetValues<ProcessType>().ToDictionary(type => type.ToString(), configuration.Group.GetStartupMinimum)
}));
File.Move(startup + ".tmp", startup, true);
while (true)
{
    bool stopping = File.Exists(Path.Combine(runDir, ServerRunFiles.StopProcessPrefix + key));
    if (stopping && !File.Exists(Path.Combine(runDir, "ignore-stop")))
    {
        return;
    }
    Thread.Sleep(20);
}

'@ | Set-Content -LiteralPath "$fixture/Program.cs"

function Invoke-Entry([string]$Name, [string[]]$Options = @(), [int]$ExpectedExit = 0)
{
    Write-Output "检查 $Name $($Options -join ' ')"
    $capture = Join-Path $checkout 'entry-output.log'
    $info = [Diagnostics.ProcessStartInfo]::new($env:ComSpec)
    $info.Arguments = '/d /s /c ""' + "$scripts/$Name.bat" + '" ' + ($Options -join ' ') + ' > "' + $capture + '" 2>&1"'
    $info.WorkingDirectory = $checkout
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.Environment['TGAME_NONINTERACTIVE'] = '1'
    $null = $info.Environment.Remove([TGame.EngineEnvironment]::Config)
    $child = [Diagnostics.Process]::Start($info)
    try
    {
        if (!$child.WaitForExit(15000))
        {
            $child.Kill($true)
            throw "$Name 检查超时。"
        }
        $text = [IO.File]::ReadAllText($capture)
        Assert-True ($child.ExitCode -eq $ExpectedExit) "$Name 退出码 $($child.ExitCode)，预期 $ExpectedExit`n$text"
    }
    finally
    {
        $child.Dispose()
    }
}

function Get-TestProcesses
{
    $pattern = [IO.Path]::GetFileNameWithoutExtension([TGame.ServerRunFiles]::ExecutableName)
    @(Get-Process -Name $pattern -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($checkout + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
    })
}

function Read-TestStartup([Diagnostics.Process]$Child)
{
    $path = Join-Path $runDir "$($Child.Id).started.json"
    $deadline = [DateTime]::UtcNow.AddSeconds(3)
    while (!(Test-Path -LiteralPath $path))
    {
        Assert-True (!$Child.HasExited -and [DateTime]::UtcNow -lt $deadline) '假进程未完成配置读取。'
        Start-Sleep -Milliseconds 20
    }
    Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
}

function Start-ForeignTestProcess
{
    $foreignExe = Join-Path $output ([TGame.ServerRunFiles]::ExecutableName)
    $info = [Diagnostics.ProcessStartInfo]::new($foreignExe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $checkout
    $info.ArgumentList.Add([TGame.ProcessType]::RouterSvr.ToString())
    $info.ArgumentList.Add("1")
    $info.Environment[[TGame.EngineEnvironment]::Config] = "$configDir/server.yaml"
    $info.Environment[[TGame.EngineEnvironment]::RunDirectory] = $runDir
    $foreign = [Diagnostics.Process]::Start($info)
    $null = Read-TestStartup $foreign
    return $foreign
}

try
{
    Invoke-Entry 'StopAll'
    Invoke-Entry 'KillAll'
    Invoke-Entry 'StartAll'
    $first = @(Get-TestProcesses)
    Assert-True ($first.Count -eq 2) '应启动两个配置实例。'
    $runs = "$checkout/logs/custom runs"
    $management = "$checkout/logs/tools/server-scripts"
    $currentFile = "$management/current"
    $current = Split-Path ((Get-Content -LiteralPath $currentFile -Raw).Trim()) -Leaf
    $runDir = "$runs/$current"
    $routerType = [TGame.ProcessType]::RouterSvr.ToString()
    $expectedNames = @(1, 2 | ForEach-Object { [TGame.ServerProcess]::FormatName($routerType, $_) })
    $records = @($first | ForEach-Object { Read-TestStartup $_ })
    Assert-True (!(Compare-Object $expectedNames $records.Name)) '两个实例应收到各自的类型和编号。'
    $snapshot = "$checkout/build/server-runs/$current"
    $hostPath = [IO.Path]::GetFullPath((Join-Path $snapshot ([TGame.ServerRunFiles]::ExecutableName)))
    Assert-True (@(Get-ChildItem -LiteralPath $snapshot -Filter '*.exe').Count -eq 1) '运行目录应只有一份服务器程序。'
    Assert-True (!($first | Where-Object { $_.Path -ne $hostPath })) '两个实例应共用同一个可执行文件。'
    $started = $records[0]
    Assert-True ($started.Environment.Trim() -eq 'fixture-environment') '未选择本地环境配置。'
    Assert-True ($started.Minimums.RouterSvr -eq 2) '运行时连接门槛应与启动数量相同。'
    Assert-True ($started.ConfigurationPath -eq [IO.Path]::GetFullPath("$configDir/server.yaml")) '进程应直接读取选中的源配置。'
    Assert-True (!(Test-Path -LiteralPath "$runDir/server.yaml")) '运行目录不应保存配置快照。'
    Assert-True (!(Test-Path -LiteralPath "$checkout/build/server-runs/$current/config")) '可执行副本不应复制配置。'

    Invoke-Entry 'StartAll' @('-NoBuild')
    $beforeIds = ($first.Id | Sort-Object) -join ','
    $afterIds = (@(Get-TestProcesses).Id | Sort-Object) -join ','
    Assert-True ($afterIds -eq $beforeIds) '重复启动产生了新进程。'
    $entry = Get-Content -LiteralPath "$configDir/server.yaml" -Raw
    $first[0].Kill()
    $first[0].WaitForExit()
    Invoke-Entry 'StartAll' @('-NoBuild')
    $restored = @(Get-TestProcesses)
    Assert-True ($restored.Count -eq 2 -and $restored.Id -contains $first[1].Id) '补起不应重启存活进程。'
    Assert-True ((Split-Path ((Get-Content -LiteralPath $currentFile -Raw).Trim()) -Leaf) -eq $current) '补起必须复用当前运行目录。'

    $replacement = $restored | Where-Object { $_.Id -ne $first[1].Id }
    Assert-True ((Read-TestStartup $replacement).Name -eq $started.Name) '应补起刚才退出的实例编号。'

    Invoke-Entry ('Start' + $routerType) @('-NoBuild', '-Slot', '5')
    $running = @(Get-TestProcesses)
    Assert-True ($running.Count -eq 3) '单类型入口应新增一个实例。'
    $added = $running | Where-Object { $_.Id -notin $restored.Id }
    Assert-True ((Read-TestStartup $added).Name -eq [TGame.ServerProcess]::FormatName($routerType, 5)) '单类型入口应使用指定编号。'

    if ($StartupOnly)
    {
        Invoke-Entry ('Start' + $routerType) @('-Slot', '-1') 1
        # 同名程序在其他目录运行，且本组有一个进程尚未写出实例名。
        $foreign = Start-ForeignTestProcess
        $key = [TGame.ServerRunFiles]::ProcessKey($added.Id, $added.StartTime.ToUniversalTime().Ticks)
        Remove-Item -LiteralPath (Join-Path $runDir ([TGame.ServerRunFiles]::IdentityPrefix + $key))
        Invoke-Entry 'StopAll'
        Assert-True (!$foreign.HasExited) '正常停止误伤了其他目录的同名进程。'
        Assert-True (@(Get-TestProcesses).Count -eq 1) '正常停止后本组仍有进程。'
        Write-Output 'PASS：BAT 共用可执行文件、按编号启动/补起、源配置路径、正常停止、同名进程隔离和参数错误退出码。'
        return
    }

    $lock = [IO.File]::Open("$management/manage.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    try
    {
        Invoke-Entry 'StartAll' @('-NoBuild') 1
    }
    finally
    {
        $lock.Dispose()
    }

    Invoke-Entry 'StopAll'
    Assert-True (@(Get-TestProcesses).Count -eq 0) '正常停止后仍有进程。'
    # 模拟构建目录已清理，只留下运行记录。
    $missingSnapshot = '19990101-000000-0000000'
    $null = New-Item -ItemType Directory -Path "$runs/$missingSnapshot"
    Set-Content -LiteralPath $currentFile -Value "logs/custom runs/$missingSnapshot"
    $counts[[TGame.ProcessType]::RouterSvr.ToString()] = 2
    Save-TestCounts
    Invoke-Entry 'StartAll' @('-NoBuild')
    $current = Split-Path ((Get-Content -LiteralPath $currentFile -Raw).Trim()) -Leaf
    $runDir = "$runs/$current"
    Set-Content -LiteralPath "$runDir/ignore-stop" -Value ''
    Invoke-Entry 'StopAll' @('-TimeoutSeconds', '1') 1
    Assert-True (@(Get-TestProcesses).Count -eq 2) '正常停止超时不能偷偷强退。'

    $foreign = Start-ForeignTestProcess
    # 紧急强退不依赖用于启动数量的配置记录。
    Remove-Item -LiteralPath "$configDir/server.yaml"
    Invoke-Entry 'KillAll'
    Assert-True (!$foreign.HasExited) '误杀了不同路径的同名进程。'
    Assert-True (@(Get-TestProcesses).Count -eq 1) '强退未清理当前运行组。'
    $foreign.Kill()
    $foreign.WaitForExit()

    Set-Content -LiteralPath $currentFile -Value '../outside'
    Invoke-Entry 'KillAll' @() 1
    Set-Content -LiteralPath $currentFile -Value "logs/custom runs/$current"
    Set-Content -LiteralPath "$configDir/server.yaml" -Value $entry
    Remove-Item -LiteralPath "$output/TGame.Server.exe"
    Invoke-Entry 'StartAll' @('-NoBuild') 1
    foreach ($invalid in @('{}', '{"runDirectory":""}', '{"runDirectory":"C:/absolute"}'))
    {
        Set-Content -LiteralPath "$configDir/server.yaml" -Value $invalid
        Invoke-Entry 'StartAll' @('-NoBuild') 1
    }
    Write-Output 'PASS：独立 BAT、按类型启动/补起、源配置路径、类型和编号、运行目录、互斥、正常停止/超时、强退及同名进程隔离。'
}
finally
{
    foreach ($child in @(Get-TestProcesses))
    {
        $child.Kill()
        $child.WaitForExit()
        $child.Dispose()
    }
}
