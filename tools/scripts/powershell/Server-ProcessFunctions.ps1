#requires -Version 7.0

. (Join-Path $PSScriptRoot 'Import-ServerTypes.ps1')

function Get-ServerRunProcesses([string]$Snapshot)
{
    if (!(Test-Path -LiteralPath $Snapshot -PathType Container))
    {
        return
    }

    foreach ($file in Get-ChildItem -LiteralPath $Snapshot -Filter '*.exe')
    {
        $slot = $null
        if (![TGame.ServerProcess]::TryParse($file.BaseName, [ref]$slot))
        {
            continue
        }

        foreach ($candidate in Get-Process -Name $file.BaseName -ErrorAction SilentlyContinue)
        {
            $keep = $false
            try
            {
                # 持有内核句柄后核对完整路径，后续操作不重新按 PID 寻找目标。
                $null = $candidate.Handle
                if ($candidate.HasExited)
                {
                    continue
                }

                if ([string]::Equals($candidate.MainModule.FileName, $file.FullName, [StringComparison]::OrdinalIgnoreCase))
                {
                    $keep = $true
                    [pscustomobject]@{ Slot = $slot; Process = $candidate }
                }
            }
            catch
            {
                if (!$candidate.HasExited)
                {
                    throw
                }
            }
            finally
            {
                if (!$keep)
                {
                    $candidate.Dispose()
                }
            }
        }
    }
}

function Open-ServerRun([string]$Root, [bool]$Starting, [bool]$NoBuild)
{
    # 管理记录使用固定位置，停止进程不依赖源配置。
    $management = [IO.Directory]::CreateDirectory((Join-Path $Root 'logs/tools/server-scripts')).FullName
    $lock = [IO.File]::Open((Join-Path $management 'manage.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try
    {
        $currentFile = Join-Path $management 'current'
        $context = @{ Root = $Root; Lock = $lock; RunDirectory = $null; Snapshot = $null; Group = $null; ConfigurationPath = $null }
        if ($Starting)
        {
            $selected = [Environment]::GetEnvironmentVariable([TGame.EngineEnvironment]::Config)
            if ([string]::IsNullOrWhiteSpace($selected))
            {
                $selected = [TGame.ServerConfiguration]::ConfigurationPath
            }
            $configuration = [TGame.ServerConfiguration]::new([IO.Path]::GetFullPath($selected, $Root))
            $context.Group = $configuration.Group
            $context.ConfigurationPath = $configuration.SourcePath
        }
        if (Test-Path -LiteralPath $currentFile)
        {
            $relativeRun = [IO.File]::ReadAllText($currentFile).Trim()
            if ([string]::IsNullOrWhiteSpace($relativeRun) -or [IO.Path]::IsPathRooted($relativeRun))
            {
                throw "运行组记录无效：$currentFile"
            }
            $context.RunDirectory = [IO.Path]::GetFullPath($relativeRun, $Root)
            $name = [IO.Path]::GetFileName($context.RunDirectory)
            if ($name -notmatch '\A[0-9]{8}-[0-9]{6}-[0-9]{7}\z')
            {
                throw "运行组记录无效：$currentFile"
            }

            $context.Snapshot = Join-Path $Root "build/server-runs/$name"
            $live = @(Get-ServerRunProcesses $context.Snapshot)
            $alive = $live.Count -gt 0
            foreach ($item in $live)
            {
                $item.Process.Dispose()
            }

            if (!$Starting -or $alive)
            {
                return $context
            }
        }

        if (!$Starting)
        {
            return $context
        }

        $runs = $configuration.ResolveRunDirectory($Root)

        if (!$NoBuild)
        {
            & dotnet build (Join-Path $Root 'code/server/app/TGame.Server.csproj') --nologo | Out-Host
            if ($LASTEXITCODE -ne 0)
            {
                throw "服务器构建失败，退出码 $LASTEXITCODE。"
            }
        }

        $source = Join-Path $Root 'build/bin/TGame.Server/debug'
        if (!(Test-Path -LiteralPath (Join-Path $source 'TGame.Server.exe')))
        {
            throw '没有可用的服务器编译产物，请去掉 -NoBuild 后重试。'
        }

        $name = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff', [Globalization.CultureInfo]::InvariantCulture)
        $snapshot = Join-Path $Root "build/server-runs/$name"
        $runDirectory = Join-Path $runs $name
        $null = New-Item -ItemType Directory -Path $snapshot
        foreach ($file in Get-ChildItem -LiteralPath $source)
        {
            if ($file.Name -eq 'config')
            {
                continue
            }
            Copy-Item -LiteralPath $file.FullName -Destination $snapshot -Recurse
        }

        $relativeRunDirectory = [IO.Path]::GetRelativePath($Root, $runDirectory)
        $null = [IO.Directory]::CreateDirectory($runDirectory)

        # 先发布当前组，再启动子进程；即使脚本中断，下次仍可接管。
        [IO.File]::WriteAllText($currentFile + '.tmp', $relativeRunDirectory)
        [IO.File]::Move($currentFile + '.tmp', $currentFile, $true)
        $context.RunDirectory = $runDirectory
        $context.Snapshot = $snapshot
        return $context
    }
    catch
    {
        $lock.Dispose()
        throw
    }
}

function Start-ServerProcess([hashtable]$Context, [TGame.ProcessType]$Type, [int]$Slot)
{
    $live = @(Get-ServerRunProcesses $Context.Snapshot)
    try
    {
        $used = @($live | Where-Object { $_.Slot.Type -eq $Type } | ForEach-Object { $_.Slot.ChannelId })
        if ($Slot -gt 0 -and $used -contains $Slot)
        {
            Write-Output "$([TGame.ServerProcess]::FormatName($Type.ToString(), $Slot)) 启动槽位已运行。"
            return
        }

        if ($Slot -eq 0)
        {
            $Slot = 1
            while ($used -contains $Slot)
            {
                $Slot++
            }
        }
    }
    finally
    {
        foreach ($item in $live)
        {
            $item.Process.Dispose()
        }
    }

    $slotName = [TGame.ServerProcess]::FormatName($Type.ToString(), $Slot)
    $exe = Join-Path $Context.Snapshot "$slotName.exe"
    if (!(Test-Path -LiteralPath $exe))
    {
        Copy-Item -LiteralPath (Join-Path $Context.Snapshot 'TGame.Server.exe') -Destination $exe
    }

    $configKey = [TGame.EngineEnvironment]::Config
    $runKey = [TGame.EngineEnvironment]::RunDirectory
    $logKey = [TGame.EngineEnvironment]::LogRoot
    $previousConfig = [Environment]::GetEnvironmentVariable($configKey)
    $previousRun = [Environment]::GetEnvironmentVariable($runKey)
    $previousLog = [Environment]::GetEnvironmentVariable($logKey)
    try
    {
        [Environment]::SetEnvironmentVariable($configKey, $Context.ConfigurationPath)
        [Environment]::SetEnvironmentVariable($runKey, $Context.RunDirectory)
        [Environment]::SetEnvironmentVariable($logKey, (Join-Path $Context.Root 'logs/server'))
        # ShellExecute 启动独立隐藏进程，避免服务器继承调用者的输出管道。
        $child = Start-Process -FilePath $exe -ArgumentList $Type.ToString() -WorkingDirectory $Context.Root -WindowStyle Hidden -PassThru
        try
        {
            if ($child.WaitForExit(100))
            {
                throw "$slotName 启动后退出，退出码 $($child.ExitCode)。请检查环境配置和服务器日志。"
            }
            Write-Output "$slotName 启动槽位已拉起，PID $($child.Id)；实际实例编号由 ZooKeeper 分配。"
        }
        finally
        {
            $child.Dispose()
        }
    }
    finally
    {
        [Environment]::SetEnvironmentVariable($configKey, $previousConfig)
        [Environment]::SetEnvironmentVariable($runKey, $previousRun)
        [Environment]::SetEnvironmentVariable($logKey, $previousLog)
    }
}

function Stop-ServerProcessBatch([hashtable]$Context, [array]$Batch, [bool]$Force, [int]$TimeoutSeconds)
{
    foreach ($item in $Batch)
    {
        $child = $item.Process
        if ($child.HasExited)
        {
            continue
        }

        if ($Force)
        {
            $child.Kill()
        }
        else
        {
            $key = [TGame.ServerRunFiles]::ProcessKey($child.Id, $child.StartTime.ToUniversalTime().Ticks)
            $signal = Join-Path $Context.RunDirectory ([TGame.ServerRunFiles]::StopProcessPrefix + $key)
            [IO.File]::WriteAllText($signal, '')
        }
    }

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while (@($Batch | Where-Object { !$_.Process.HasExited }).Count -gt 0)
    {
        if ([DateTime]::UtcNow -ge $deadline)
        {
            $names = @($Batch | Where-Object { !$_.Process.HasExited } | ForEach-Object { $_.Slot.Name })
            if ($names.Count -eq 0)
            {
                break
            }
            throw "等待 $($names -join '、') 退出超过 $TimeoutSeconds 秒。请检查仍在运行的进程后重试，或执行 KillAll.bat。"
        }
        Start-Sleep -Milliseconds 100
    }
}

function Stop-ServerProcesses([hashtable]$Context, [bool]$Force, [int]$TimeoutSeconds)
{
    if (!$Context.Snapshot)
    {
        Write-Output '没有脚本管理的运行组。'
        return
    }

    $live = @(Get-ServerRunProcesses $Context.Snapshot)
    try
    {
        if ($Force)
        {
            Stop-ServerProcessBatch $Context $live $true $TimeoutSeconds
        }
        else
        {
            $bases = @($live | Where-Object { $_.Slot.Type -eq [TGame.ProcessType]::BaseSvr })
            Stop-ServerProcessBatch $Context $bases $false $TimeoutSeconds

            $remaining = @($live | Where-Object { $_.Slot.Type -ne [TGame.ProcessType]::BaseSvr })
            Stop-ServerProcessBatch $Context $remaining $false $TimeoutSeconds
        }
        Write-Output "已结束 $($live.Count) 个脚本管理的进程。"
    }
    finally
    {
        foreach ($item in $live)
        {
            $item.Process.Dispose()
        }
    }
}
