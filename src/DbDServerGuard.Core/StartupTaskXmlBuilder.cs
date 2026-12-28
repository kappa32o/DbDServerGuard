using System.Net;
using System.Security;
using System.Text.RegularExpressions;

namespace DbDServerGuard.Core;

/// <summary>
/// Windows タスクスケジューラへ「ログオン時に最上位の特権でトレイ常駐起動」するタスクを登録するための XML を生成する。
/// バッテリー駆動時の停止や 72 時間タイムアウト制限を無効化し、常駐用途に適した定義を作成する。
/// </summary>
public static class StartupTaskXmlBuilder
{
    public const string TaskName = "DbDServerGuard";
    public const string MinimizedArgument = "--minimized";

    /// <summary>タスク定義の XML から、起動する実行ファイルのパスを取り出す。</summary>
    public static string? ExtractCommand(string taskXml)
    {
        var match = Regex.Match(taskXml, "<Command>(.*?)</Command>", RegexOptions.Singleline);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim().Trim('"') : null;
    }

    public static string BuildLogonTaskXml(string executablePath, string workingDirectory, string userId)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("実行ファイルパスが空です。", nameof(executablePath));
        }

        var escapedExe = SecurityElement.Escape(executablePath);
        var escapedWorkDir = SecurityElement.Escape(workingDirectory);
        var escapedUser = SecurityElement.Escape(userId);
        var escapedArgs = SecurityElement.Escape(MinimizedArgument);

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>DbDServerGuard を Windows ログオン時に管理者権限でタスクトレイ常駐起動します。</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escapedExe}</Command>
      <Arguments>{escapedArgs}</Arguments>
      <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }
}
