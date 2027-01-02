; 独立用户级安装；编译输入仅为build.py生成的同一运行产物。
#ifndef RuntimeDir
  #define RuntimeDir "..\dist\Zhulong"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef AppVersion
  #error "Use desktop/build_installer.py to pass AppVersion."
#endif
#ifndef VersionInfoNumber
  #error "Use desktop/build_installer.py to pass VersionInfoNumber."
#endif

[Setup]
AppId={{4332A2F6-91D8-4441-897C-77A711B7E568}
AppName=烛龙新版
AppVersion={#AppVersion}
AppVerName=烛龙新版 {#AppVersion}
AppPublisher=Zhulong
DefaultDirName={localappdata}\Programs\Zhulong
DefaultGroupName=烛龙新版
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
AppMutex=Local\ZhulongNextInstance
SetupMutex=ZhulongNextSetup-4332A2F6-91D8-4441-897C-77A711B7E568
CloseApplications=no
RestartApplications=no
AllowNoIcons=yes
SetupIconFile={#RuntimeDir}\Assets\zhulong-next.ico
UninstallDisplayIcon={app}\Assets\zhulong-next.ico
UninstallDisplayName=烛龙新版
OutputDir={#OutputDir}
OutputBaseFilename=Zhulong-{#AppVersion}-setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#VersionInfoNumber}

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked
#ifdef PawnIOInstaller
Name: "cputemperature"; Description: "安装 PawnIO 2.2.0 官方签名驱动，用于读取 CPU 温度（需要管理员权限）"; GroupDescription: "硬件监测"; Flags: unchecked checkedonce; Check: OfferPawnIO
#endif

[Files]
#ifdef PawnIOInstaller
; 放在固实压缩数据的前端，仅在已勾选的交互安装中临时提取。
Source: "{#PawnIOInstaller}"; DestName: "PawnIO_setup.exe"; Flags: dontcopy
#endif
; 数据、更新暂存、源码及调试文件不进入安装包；安装标记由PostInstall单独生成。
Source: "{#RuntimeDir}\*"; DestDir: "{app}"; Excludes: "\data,\data\*,\updates,\updates\*,\installation.json,*.cs,*.csproj,*.sln,*.py,*.pyc,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\烛龙新版"; Filename: "{app}\Zhulong.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\zhulong-next.ico"
Name: "{autodesktop}\烛龙新版"; Filename: "{app}\Zhulong.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\zhulong-next.ico"; Tasks: desktopicon
Name: "{group}\卸载烛龙新版"; Filename: "{uninstallexe}"

[UninstallDelete]
; 只删除本安装器生成的形态标记，data/updates始终保留。
Type: files; Name: "{app}\installation.json"

#ifdef EnableOwnedTaskCleanup
[UninstallRun]
; 仅在程序已实现并验证该参数后显式启用，绝不按通用任务名删除。
Filename: "{app}\Zhulong.exe"; Parameters: "--uninstall-tasks"; Flags: runhidden waituntilterminated; RunOnceId: "CleanupZhulongOwnedTasks"
#endif

[Code]
#ifdef PawnIOInstaller
function OfferPawnIO: Boolean;
begin
  Result := not WizardSilent and not RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

procedure InstallOptionalPawnIO;
var
  SetupFile: String;
  Code: Integer;
begin
  if not OfferPawnIO or not WizardIsTaskSelected('cputemperature') then Exit;
  try
    ExtractTemporaryFile('PawnIO_setup.exe');
    SetupFile := ExpandConstant('{tmp}\PawnIO_setup.exe');
    if CompareText(GetSHA256OfFile(SetupFile), '{#PawnIOSHA256}') <> 0 then
      RaiseException('PawnIO 安装器完整性校验失败。');
    if not ShellExec('runas', SetupFile, '-install -silent', ExpandConstant('{tmp}'),
      SW_SHOWNORMAL, ewWaitUntilTerminated, Code) then
      RaiseException(SysErrorMessage(Code));
    case Code of
      0: Log('PawnIO 2.2.0 installed.');
      3010: MsgBox('PawnIO 已安装。请在方便时重启 Windows 以启用 CPU 温度读取。', mbInformation, MB_OK);
    else
      RaiseException('PawnIO 返回错误码 ' + IntToStr(Code) + '。');
    end;
  except
    MsgBox('未完成可选 CPU 温度驱动安装。烛龙其他功能可正常使用。' + #13#10 +
      GetExceptionMessage, mbInformation, MB_OK);
  end;
end;
#endif

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not SaveStringToFile(ExpandConstant('{app}\installation.json'),
      '{"mode":"installed","version":"{#AppVersion}"}', False) then
      RaiseException('Cannot write installation.json.');
#ifdef PawnIOInstaller
    InstallOptionalPawnIO;
#endif
  end;
end;
