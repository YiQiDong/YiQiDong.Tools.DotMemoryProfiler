using System.Diagnostics;
using Quick.Fields;
using Quick.Protocol;
using Quick.Shell.Utils;
using YiQiDong.Agent;
using YiQiDong.Core;
using YiQiDong.Core.Utils;
using YiQiDong.Protocol.V1.Model;

namespace YiQiDong.Tools.DotMemoryProfiler.Functions;

public class Analyze : AbstractSessionFunction
{
    public override string Name => "分析";
    public Analyze() : base(null, null) { }
    public Analyze(string sessionId, QpChannel channel) : base(sessionId, channel) { }
    public override AbstractSessionFunction Create(string sessionId, QpChannel channel) => new Analyze(sessionId, channel);

    private string INPUT_PROCESS_ID = nameof(INPUT_PROCESS_ID);
    private string BTN_PROFILING_TYPE = nameof(BTN_PROFILING_TYPE);
    private string BTN_ATTACH_PROCESS = nameof(BTN_ATTACH_PROCESS);
    private string BTN_SHOWHELP = nameof(BTN_SHOWHELP);
    private string BTN_FORCE_GC = nameof(BTN_FORCE_GC);
    private string BTN_GET_SNAPSHOT = nameof(BTN_GET_SNAPSHOT);
    private string BTN_DETACH_PROCESS = nameof(BTN_DETACH_PROCESS);

    private int targetProcessId = 0;
    private Process targetProcess;
    private Process analyzeProcess;
    private CancellationTokenSource cts;
    private bool isConnected = false;

    public override FieldForGet[] Execute(FunctionRequest request)
    {
        if (request != null)
        {
            targetProcessId = int.Parse(request.GetFieldValue(nameof(INPUT_PROCESS_ID)));

            if (request.IsFieldIdsMatch("*", BTN_ATTACH_PROCESS))
            {
                try
                {
                    attachToProcess();
                }
                catch (Exception ex)
                {
                    AgentContext.LogError("附加到进程时出错，原因：" + ExceptionUtils.GetExceptionMessage(ex));
                }
            }
            else if (request.IsFieldIdsMatch(BTN_SHOWHELP))
            {
                writeCommand("##dotMemory[\"help\"]");
            }
            else if (request.IsFieldIdsMatch(BTN_FORCE_GC))
            {
                writeCommand("##dotMemory[\"force-gc\"]");
            }
            else if (request.IsFieldIdsMatch(BTN_GET_SNAPSHOT))
            {
                writeCommand("##dotMemory[\"get-snapshot\"]");
            }
            else if (request.IsFieldIdsMatch("*", BTN_DETACH_PROCESS))
            {
                detachFromProcess();
            }
        }
        var list = new List<FieldForGet>()
        {
            new ()
            {
                Type = FieldType.ButtonGroup,
                MarginRight = 2,
                Children =
                [
                    new()
                    {
                        Id = nameof(INPUT_PROCESS_ID),
                        Input_PrependText = "进程编号",
                        Type = FieldType.InputNumber,
                        Input_ReadOnly = isConnected,
                        Value = request?.GetFieldValue(nameof(INPUT_PROCESS_ID)) ?? targetProcessId.ToString(),
                        Input_AppendChildren =
                        [
                            isConnected?
                            new()
                            {
                                Id = BTN_DETACH_PROCESS,
                                Name = "分离",
                                Type = FieldType.Button,
                                Theme = FieldTheme.Danger
                            }:
                            new()
                            {
                                Id = BTN_ATTACH_PROCESS,
                                Name = "附加",
                                Type = FieldType.Button,
                                Theme = FieldTheme.Primary
                            }
                        ]
                    },
                ]
            }
        };
        if (isConnected)
            list.Add(new()
            {
                Type = FieldType.ButtonGroup,
                PaddingBottom = 3,
                Children =
                [
                    /*
                    new()
                    {
                        Id = BTN_SHOWHELP,
                        Name = "显示帮助",
                        Type = FieldType.Button
                    },
                    */
                    new()
                    {
                        Id = BTN_FORCE_GC,
                        Name = "强制GC",
                        Type = FieldType.Button,
                        Input_Disabled = !isConnected
                    },
                    new()
                    {
                        Id = BTN_GET_SNAPSHOT,
                        Name = "获取快照",
                        Type = FieldType.Button,
                        Input_Disabled = !isConnected
                    },
                ]
            });
        return list.ToArray();
    }

    private void writeCommand(string cmd)
    {
        try
        {
            analyzeProcess.StandardInput.WriteLine(cmd);
            analyzeProcess.StandardInput.Flush();
        }
        catch (Exception ex)
        {
            AgentContext.LogError($"发送指令[{cmd}]时出错，原因：" + ExceptionUtils.GetExceptionMessage(ex));
        }
    }

    private void attachToProcess()
    {
        targetProcess = Process.GetProcessById(targetProcessId);
        if (targetProcess == null)
            throw new ArgumentException($"未找到编号为[{targetProcessId}]的进程。");
        cts?.Cancel();
        cts = new();
        var cancellationToken = cts.Token;
        var snapshotFolder = Path.Combine(AgentContext.Container.ContainerFolder, "snapshots");
        if (!Directory.Exists(snapshotFolder))
            Directory.CreateDirectory(snapshotFolder);
        var snapshotFile = Path.Combine(snapshotFolder, $"snapshot_{targetProcess.Id}_{DateTime.Now:yyyyMMddHHmmss}.dmw");
        var psi = ProcessUtils.CreateProcessStartInfo("dotmemory",
            "attach",
            targetProcessId.ToString(),
            "--overwrite",
            "--service-output",
            "--service-input=stdin",
            $"--save-to-file={snapshotFile}");
        psi = ProcessUtils.ProcessProcessStartInfo(psi);
        analyzeProcess = Process.Start(psi);
        //处理输出
        Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested && !analyzeProcess.HasExited)
            {
                var line = await analyzeProcess.StandardOutput.ReadLineAsync(cancellationToken);
                if (line.StartsWith("##dotMemory[\"connected\""))
                {
                    isConnected = true;
                    AgentContext.LogInfo($"分析进程[{analyzeProcess.Id}]已附加到进程[{targetProcess.Id}]");
                }
                else if (line.StartsWith("##dotMemory[\"disconnect\""))
                {
                    isConnected = false;
                }
                AgentContext.LogInfo(line);
            }
        });
        //处理错误
        Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested && !analyzeProcess.HasExited)
            {
                var line = await analyzeProcess.StandardError.ReadLineAsync(cancellationToken);
                if (string.IsNullOrEmpty(line))
                {
                    await Task.Delay(100);
                    continue;
                }
                AgentContext.LogError(line);
            }
        });
        //等待进程退出
        Task.Run(async () =>
        {
            try
            {
                await analyzeProcess.WaitForExitAsync();
                isConnected = false;
                cts.Cancel();
                await Task.Delay(1000);
                OnSessionChanged(Execute(null));
                AgentContext.LogInfo($"分析进程[{analyzeProcess.Id}]已退出，退出码：{analyzeProcess.ExitCode}");
            }
            catch (Exception ex)
            {
                AgentContext.LogError($"等待分析进程[{analyzeProcess.Id}]退出时出错，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
            }
        });
        while (true)
        {
            Thread.Sleep(1000);
            if (isConnected || analyzeProcess.HasExited)
                break;
        }
        //定时刷新
        Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(1000, cancellationToken);
                OnSessionChanged(Execute(null));
            }
        });
    }

    private void detachFromProcess()
    {
        if (analyzeProcess.HasExited)
            return;
        writeCommand("##dotMemory[\"disconnect\"]");
        analyzeProcess.WaitForExit(10000);
        if (!analyzeProcess.HasExited)
            analyzeProcess.Kill();
        AgentContext.LogInfo("已从进程分离");
    }

    public override void Start()
    {
        OnSessionChanged(Execute(null));
    }

    public override void Stop()
    {
        detachFromProcess();
        cts?.Cancel();
    }
}

/*
attach命令说明
~~~~~~~~~~~~~~

Attach to running .NET application and get memory snapshot by condition or using the API

Usage: dotmemory attach [--service-output|-s] [--service-input=null|stdin|<file-path>] [--temp-dir=<dir-path>] [<core-options>] <process-spec> [--timeout|-t=<time>] <control-spec> <save-to-spec> [--saving-mode=<saving-mode>]

  [--service-output|-s]           Enable output service messages (sent to stdout)
                                  To see details, use: dotmemory help service-messages
  [--service-input=null|stdin|<file-path>]
                                  Enable input service messages (read from stdin, by default)
                                  To see details, use: dotmemory help service-messages
  
  [--temp-dir=<dir-path>]         Path for temporary files. Default: $TMPDIR
                                  Important! Both dotmemory and profiled process must have write permission to specifie
                                  d directory
  
  [<core-options>]                Advanced options.
                                  For details, run: dotmemory help core-options
  
  <process-spec>: <pid-spec> | <name-spec>
  
    <pid-spec>: <pid>
    Specify running process by process ID (PID)
    ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
    
      <pid>                           PID. Must be an integer
    
    <name-spec>: <process-name> [--all|-a]
    Specify running process by name
    ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
    
      <process-name>                  Process name (extension is optional)
                                      If name is an integer, specify process name with the extension, e.g. "1234.exe"
                                      (win) or "1234." (linux, macos)
                                      If there are more than one process with the same name, use additional options
                                      to remove the ambiguity:
      [--all|-a]                        profile all processes with the specified name
  
  [--timeout|-t=<time>]           Max profiling time: <hh:mm:ss> or <int>{s|m|h|d}. Stop profiling when timeout
                                  expires
  
  <control-spec>: <triggers-control> | <api-control>
  Specify how to control profiling: using triggers or API. See details below
  
    <triggers-control>: [<trigger-spec> [<trigger-spec>...]] [--trigger-delay=<interval>] [--trigger-max-snapshots|-m=<number>]
    Get snapshot by setting condition-based trigger
    ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
    
      <trigger-spec>: <trigger-on-activation> | <trigger-timer> | <trigger-mem-inc> | <trigger-mem-limit>
      
        <trigger-on-activation>: --trigger-on-activation
        Get snapshot as soon as the profiler is ready to do it.
        ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
        
          --trigger-on-activation         Get snapshot as soon as the profiler is ready to do it. Could be used
                                          to get a "base" snapshot at application start
        
        <trigger-timer>: --trigger-timer|-T[=<period>]
        Get snapshot periodically by timer.
        ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
        
          --trigger-timer|-T[=<period>]   Get snapshots periodically: <hh:mm:ss> or <int>{s|m|h|d}. Default: 0:01:00
        
        <trigger-mem-inc>: --trigger-mem-inc|-I[=<value>] [--trigger-baseline|-B=<value>]
        Get snapshot when memory consumption increases by the specified value.
        ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
        
          --trigger-mem-inc|-I[=<value>]  Get snapshot when memory consumption increases by the specified value:
                                          <int>{kb|mb|gb|%}. Default: 10%
          [--trigger-baseline|-B=<value>] Trigger baseline: <int>{kb|mb|gb}
        
        <trigger-mem-limit>: --trigger-mem-limit|-L[=<value>]
        Get snapshot when memory consumption exceeds the specified limit.
        ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
        
          --trigger-mem-limit|-L[=<value>]
                                          Get snapshot when memory consumption exceeds the specified limit: <int>{kb|mb
                                          |gb}. Default: 2gb
      
      [--trigger-delay=<interval>]    Activate triggers after given interval: <int>{s|m|h} (might be useful to skip
                                      startup phase)
      [--trigger-max-snapshots|-m=<number>]
                                      Max number of snapshots taken by using triggers
      
    Get snapshot by sending messages to stdin
    ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
    
      You can control profiling from external process by writing service messages to stdin of dotmemory
      To see details, use: dotmemory help service-messages
    
    <api-control>: --use-api|-A
    Get snapshot using the API
    ~~~~~~~~~~~~~~~~~~~~~~~~~~
    
      --use-api|-A                    Control profiling (get snapshots, detach from process, and so on) using the
                                      API
                                      https://www.jetbrains.com/help/dotmemory/Controlling_Profiling_Process_Through_AP
                                      I.html
  
  <save-to-spec>: <save-to-dir> | <save-to-file>
  
    <save-to-dir>: [--save-to-dir|-d=<dir-path>]
    
      [--save-to-dir|-d=<dir-path>]   Path for saving snapshots. Default: (current directory)
    
    <save-to-file>: --save-to-file|-f=<file-path> [--overwrite|-o]
    
      --save-to-file|-f=<file-path>   Path (including file name) for saving snapshots
      [--overwrite|-o]                Overwrite snapshots (.dmw file) if they exist
  [--saving-mode=always|has-snapshot|postponed]
                                  Specify workspace (file with snapshots) saving mode. Default: always
                                  To get detailed help, run: dotmemory help saving-mode
  
  Examples
  ~~~~~~~~
  
    Attach to the process with PID 2025 and take snapshots every 30s:
      dotmemory attach 2025 --trigger-timer=30s
    
    Attach to all processes with the my-app name and take snapshots every 30s:
      dotmemory attach my-app --all --trigger-timer=30s
*/

/*
控制台交互说明
2025-12-12 17:31:08: [Info] You can control the profiling session by writing the following service messages to stdin:
2025-12-12 17:31:08: [Info]   ##dotMemory["force-gc", {pid:1408}]                   to force garbage collection
2025-12-12 17:31:08: [Info]   ##dotMemory["get-snapshot", {pid:1408}]               to get a memory snapshot
*/