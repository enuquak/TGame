#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Gate = $env:TGAME_GATE,
    [string]$Godot = $env:TGAME_GODOT,
    [string]$Mongo,
    [switch]$Check
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$project = 'code/client/godot'
$server = $null
Push-Location -LiteralPath $root
try
{
    if ($Mongo)
    {
        if ($Gate)
        {
            throw '本机临时库与已有 Gate 不能同时使用。'
        }
        $Mongo = (Resolve-Path -LiteralPath $Mongo).Path
    }
    if (!$Godot)
    {
        $Godot = '.local/Godot/Godot_v4.7.2-stable_mono_win64_console.exe'
    }
    if (!(Test-Path -LiteralPath $Godot -PathType Leaf))
    {
        throw '请用 -Godot 或 TGAME_GODOT 指定 Godot 4.7.2 .NET 控制台程序。'
    }

    dotnet build "$project/TGame.Desktop.csproj" --nologo -v:q
    if ($LASTEXITCODE -ne 0)
    {
        exit $LASTEXITCODE
    }
    & $Godot --headless --path $project --import
    if ($LASTEXITCODE -ne 0)
    {
        exit $LASTEXITCODE
    }

    $env:TGAME_DEMO_GATE = $null
    $env:TGAME_LOCAL_GATE = $null
    if (!$Gate)
    {
        dotnet build code/tests/engine/TGame.EngineTests.csproj --nologo -v:q
        if ($LASTEXITCODE -ne 0)
        {
            exit $LASTEXITCODE
        }

        $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $start.ArgumentList.Add('build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll')
        $start.ArgumentList.Add('--client-host')
        if ($Mongo)
        {
            $start.ArgumentList.Add($Mongo)
        }
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $server = [Diagnostics.Process]::Start($start)
        do
        {
            $line = $server.StandardOutput.ReadLine()
            if ($null -eq $line)
            {
                throw '本机试玩 Gate 启动失败。'
            }
        } while ($line -notmatch '^C05_URL (.+)$')
        $Gate = $Matches[1].Trim()
        $drain = $server.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $env:TGAME_LOCAL_GATE = $Gate
        if (!$Mongo)
        {
            $env:TGAME_DEMO_GATE = $Gate
        }
        Write-Host "本机试玩 $Gate  关闭客户端会清空账号和存档。"
    }

    $env:TGAME_GATE = $Gate
    $options = @('--path', $project)
    if ($Check)
    {
        $options += '--headless', '--quit-after', '3'
    }
    & $Godot @options
    exit $LASTEXITCODE
}
finally
{
    if ($server)
    {
        if (!$server.HasExited)
        {
            $server.StandardInput.WriteLine('stop')
            $server.WaitForExit()
        }
        $server.Dispose()
    }
    Pop-Location
}
