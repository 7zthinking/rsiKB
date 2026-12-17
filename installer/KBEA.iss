; ============================================================
;  KBEA installer - Inno Setup 6 script
;  Builds Setup.exe that offers two editions:
;    * light / slim  : framework-dependent, needs .NET 8 runtime
;    * portable      : self-contained, no runtime needed
;  Flow: welcome -> edition -> dir -> env-check -> [runtime page]
;        -> cert-checkbox -> install (old-version uninstall, cert,
;           runtime, extract) -> shortcut
;  AutoUpdate detects a previous install via the same AppId registry key and
;  silently uninstalls it at ssInstall, before extracting the new payload.
;  User data lives under %APPDATA%/KBEA (not {app}), so it is preserved.
;  Set AutoUpdate to 0 to disable the upgrade step.
;  NetBootstrap embeds official .NET 8 runtime installers and silently
;  installs whichever framework is missing (elevated via runas). On
;  failure or UAC decline it falls back to the self-contained edition.
;  Set NetBootstrap to 0 to restore the old "missing .NET -> portable" flow.
;  AppGuard detects a running KBEA/KBEA.Worker before install, closes it
;  gracefully (WM_CLOSE, then force-kill on timeout) so files are not locked,
;  and relaunches it after install only if it was running before.
;  Set AppGuard to 0 to disable the running-app handling.
;  The cert step is wrapped in {#CERT_ENABLED}: once a publicly
;  trusted signing cert is used, set it to 0 and the whole step
;  (page + files + run) disappears at compile time.
; ============================================================

#define MyAppName "知识库自进化助手"
#define MyAppNameEn "KBEA"
#define MyAppVersion "0.8.4"
#define MyAppPublisher "7zThinking"
#define MyAppURL "https://github.com/7zThinking/rsiKB"
#define MyAppExeName "KBEA.exe"
#define CertEnabled 1
#define NetBootstrap 1
#define AutoUpdate 1
#define AppGuard 1

[Setup]
AppId={{2BD64181-40F9-4227-B32C-9369121CEBEC}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
VersionInfoDescription={#MyAppName} installer
; lowest = no UAC prompt, so the unsigned setup never shows "unknown publisher" elevation
PrivilegesRequired=lowest
; Program lives in a dedicated dir, SEPARATE from user data (%APPDATA%\KBEA).
; User config (workspaces.json/profile.json/teams/...) is hardcoded by the app
; to %APPDATA%\KBEA and stays untouched across upgrades/uninstalls.
DefaultDirName={localappdata}\{#MyAppNameEn}-App
; Do not let an existing install override the default dir with its old location.
UsePreviousAppDir=no
DefaultGroupName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
OutputDir=..\artifacts\installer
OutputBaseFilename=KBEA-Setup-{#MyAppVersion}
SetupIconFile=..\artifacts\branding\branding-app.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
AllowNoIcons=yes
MinVersion=10.0.17763

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Files]
; Both payload ZIPs ship inside Setup.exe. dontcopy = compiled in, released to
; {tmp} only on demand by ExtractTemporaryFile (so only the chosen one is used).
Source: "..\artifacts\installer\payload\KBEA-Slim.zip"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
Source: "..\artifacts\installer\payload\KBEA-Portable.zip"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
#if NetBootstrap == 1
; Official MS-signed offline runtime installers, embedded (not extracted unless needed).
Source: "..\artifacts\installer\payload\KBEA-Runtime-WindowsDesktop.exe"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
Source: "..\artifacts\installer\payload\KBEA-Runtime-AspNetCore.exe"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
#endif
; Helper scripts used by Code section (never left in install dir).
Source: "extract-zip.ps1"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
#if AutoUpdate == 1
Source: "..\artifacts\installer\payload\program-manifest.txt"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
#endif
#if CertEnabled == 1
Source: "import-cert-silent.cmd"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
Source: "..\artifacts\installer\payload\7zThinking-Root-CA.cer"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
#endif

[UninstallDelete]
; {app} is now program-only (data lives in %APPDATA%\KBEA), so a full tree
; removal on uninstall is safe and makes the uninstaller complete.
Type: filesandordirs; Name: "{app}"

[Icons]
; Desktop shortcut is unconditional: the installer always creates it as requested.
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"

[Run]
; Offer "run now" only when the app was NOT running before install (ssDone
; relaunches it in that case). This avoids launching two copies.
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent; Check: ShouldOfferRun

[Code]
const
  NL = #13#10;
  TH32CS_SNAPPROCESS = $00000002;
  PROCESS_TERMINATE = $0001;
  PROCESS_QUERY_LIMITED_INFORMATION = $1000;
  WM_CLOSE = $0010;
  INVALID_HANDLE_VALUE = $FFFFFFFF;

type
  TProcessEntry32 = record
    dwSize: DWORD;
    cntUsage: DWORD;
    th32ProcessID: DWORD;
    th32DefaultHeapID: DWORD;
    th32ModuleID: DWORD;
    cntThreads: DWORD;
    th32ParentProcessID: DWORD;
    pcPriClassBase: LongInt;
    dwFlags: DWORD;
    szExeFile: array[0..259] of AnsiChar;
  end;

function CreateToolhelp32Snapshot(dwFlags: DWORD; th32ProcessID: DWORD): THandle;
  external 'CreateToolhelp32Snapshot@kernel32.dll stdcall';
function Process32First(hSnapshot: THandle; var lppe: TProcessEntry32): Boolean;
  external 'Process32First@kernel32.dll stdcall';
function Process32Next(hSnapshot: THandle; var lppe: TProcessEntry32): Boolean;
  external 'Process32Next@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function OpenProcess(dwDesiredAccess: DWORD; bInheritHandle: Boolean; dwProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function TerminateProcess(hProcess: THandle; uExitCode: DWORD): Boolean;
  external 'TerminateProcess@kernel32.dll stdcall';
function FindWindowExW(hWndParent: THandle; hWndChildAfter: THandle;
  lpszClass: Integer; lpszWindow: Integer): THandle;
  external 'FindWindowExW@user32.dll stdcall';
function GetWindowThreadProcessId(hWnd: THandle; var lpdwProcessId: DWORD): DWORD;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function PostMessage(hWnd: THandle; Msg: DWORD; wParam: LongInt; lParam: LongInt): Boolean;
  external 'PostMessageA@user32.dll stdcall';
function IsWindowVisible(hWnd: THandle): Boolean;
  external 'IsWindowVisible@user32.dll stdcall';
procedure Sleep(dwMilliseconds: DWORD);
  external 'Sleep@kernel32.dll stdcall';

var
  EditionPage: TWizardPage;
  EnvPage: TWizardPage;
  NetPage: TWizardPage;
  CertPage: TWizardPage;
  SlimRadio: TRadioButton;
  PortableRadio: TRadioButton;
  CertCheck: TCheckBox;
  NetInstallCheck: TCheckBox;
  NetInfoLabel: TLabel;
  HasNetCore, HasDesktop, HasAspNet: Boolean;
  NetStatusLabel: TLabel;
  EnvMemo: TMemo;
  ForcePortable: Boolean;
  DefaultEditionSet: Boolean;
  OldVersion: string;
  OldUninstaller: string;
  OldInstallDir: string;
  HasOldInstall: Boolean;
  WasAppRunning: Boolean;

function IsSlimSelected: Boolean;
begin
  Result := Assigned(SlimRadio) and SlimRadio.Checked;
end;

function IsPortableSelected: Boolean;
begin
  Result := (not IsSlimSelected) and Assigned(PortableRadio);
end;

function DetectOldInstall: Boolean;
var
  V, U, D: string;
begin
  Result := False;
  OldVersion := '';
  OldUninstaller := '';
  OldInstallDir := '';
  #if AutoUpdate == 1
  if RegQueryStringValue(HKCU,
       'Software\Microsoft\Windows\CurrentVersion\Uninstall\{2BD64181-40F9-4227-B32C-9369121CEBEC}_is1',
       'DisplayVersion', V) then
  begin
    OldVersion := V;
    if RegQueryStringValue(HKCU,
         'Software\Microsoft\Windows\CurrentVersion\Uninstall\{2BD64181-40F9-4227-B32C-9369121CEBEC}_is1',
         'UninstallString', U) then
      OldUninstaller := RemoveQuotes(U);
    if RegQueryStringValue(HKCU,
         'Software\Microsoft\Windows\CurrentVersion\Uninstall\{2BD64181-40F9-4227-B32C-9369121CEBEC}_is1',
         'InstallLocation', D) then
      OldInstallDir := RemoveQuotes(D);
    Result := True;
  end;
  #endif
  HasOldInstall := Result;
end;

function NetRuntimeInstalled(const FolderName: string): Boolean;
var
  FindRec: TFindRec;
  P32, P64: string;
  Found: Boolean;
begin
  Result := False;
  Found := False;
  P32 := ExpandConstant('{pf32}\dotnet\shared\' + FolderName + '\8.*');
  if FindFirst(P32, FindRec) then
  begin
    Found := True;
    FindClose(FindRec);
  end;
  if not Found then
  begin
    P64 := ExpandConstant('{pf64}\dotnet\shared\' + FolderName + '\8.*');
    if FindFirst(P64, FindRec) then
    begin
      Found := True;
      FindClose(FindRec);
    end;
  end;
  Result := Found;
end;

procedure DetectNetRuntime;
begin
  HasNetCore := NetRuntimeInstalled('Microsoft.NETCore.App');
  HasDesktop := NetRuntimeInstalled('Microsoft.WindowsDesktop.App');
  HasAspNet  := NetRuntimeInstalled('Microsoft.AspNetCore.App');
end;

function NetAllPresent: Boolean;
begin
  Result := HasNetCore and HasDesktop and HasAspNet;
end;

function NetSummary: string;
begin
  #if NetBootstrap == 1
  if NetAllPresent then
    Result := '已检测到完整的 .NET 8 运行时（桌面 + ASP.NET Core），可选轻量版。'
  else
    Result := '未检测到完整的 .NET 8 运行时；安装包内置官方运行时，将在下一步引导安装（需管理员确认）。';
  #else
  if NetAllPresent then
    Result := '已检测到完整的 .NET 8 运行时（桌面 + ASP.NET Core），可选轻量版。'
  else
    Result := '未检测到完整的 .NET 8 运行时，建议选择绿色版（自带运行时，无需安装）。';
  #endif
end;

function YN(B: Boolean): string;
begin
  if B then Result := '是' else Result := '否';
end;

{ ---------------- AppGuard: running-app detection / graceful close -------------- }

function CharBufToStr(const Buf: array of AnsiChar): AnsiString;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to High(Buf) do
  begin
    if Buf[I] = #0 then Break;
    Result := Result + AnsiChar(Buf[I]);
  end;
end;

function IsTargetProc(const Name: AnsiString): Boolean;
begin
  Result := (CompareText(Name, 'KBEA.exe') = 0) or
            (CompareText(Name, 'KBEA.Worker.exe') = 0);
end;

function GetProcNameByPid(TargetPid: DWORD; out Name: AnsiString): Boolean;
var
  Snap: THandle;
  PE: TProcessEntry32;
begin
  Result := False;
  Name := '';
  Snap := CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if Snap = INVALID_HANDLE_VALUE then Exit;
  try
    PE.dwSize := SizeOf(PE);
    if not Process32First(Snap, PE) then Exit;
    repeat
      if PE.th32ProcessID = TargetPid then
      begin
        Name := CharBufToStr(PE.szExeFile);
        Result := True;
        Break;
      end;
    until not Process32Next(Snap, PE);
  finally
    CloseHandle(Snap);
  end;
end;

function AnyTargetProcess: Boolean;
var
  Snap: THandle;
  PE: TProcessEntry32;
  Found: Boolean;
begin
  Result := False;
  #if AppGuard == 1
  Snap := CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if Snap = INVALID_HANDLE_VALUE then Exit;
  try
    PE.dwSize := SizeOf(PE);
    if not Process32First(Snap, PE) then Exit;
    Found := False;
    repeat
      if IsTargetProc(CharBufToStr(PE.szExeFile)) then
      begin
        Found := True;
        Break;
      end;
    until not Process32Next(Snap, PE);
    Result := Found;
  finally
    CloseHandle(Snap);
  end;
  #endif
end;

procedure KillTargetProcesses;
var
  Snap: THandle;
  PE: TProcessEntry32;
  HP: THandle;
begin
  #if AppGuard == 1
  Snap := CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if Snap = INVALID_HANDLE_VALUE then Exit;
  try
    PE.dwSize := SizeOf(PE);
    if not Process32First(Snap, PE) then Exit;
    repeat
      if IsTargetProc(CharBufToStr(PE.szExeFile)) then
      begin
        Log('[KBEA] force killing pid ' + IntToStr(PE.th32ProcessID));
        HP := OpenProcess(PROCESS_TERMINATE, False, PE.th32ProcessID);
        if HP <> 0 then
        begin
          TerminateProcess(HP, 0);
          CloseHandle(HP);
        end;
      end;
    until not Process32Next(Snap, PE);
  finally
    CloseHandle(Snap);
  end;
  #endif
end;

procedure CloseTargetWindows;
var
  HWnd: THandle;
  Pid: DWORD;
  ProcName: AnsiString;
begin
  #if AppGuard == 1
  HWnd := 0;
  repeat
    HWnd := FindWindowExW(0, HWnd, 0, 0);
    if HWnd = 0 then Break;
    if IsWindowVisible(HWnd) then
    begin
      GetWindowThreadProcessId(HWnd, Pid);
      if GetProcNameByPid(Pid, ProcName) and IsTargetProc(ProcName) then
        PostMessage(HWnd, WM_CLOSE, 0, 0);
    end;
  until HWnd = 0;
  #endif
end;

function WaitForTargetExit(MaxMs: Integer): Boolean;
var
  Elapsed: Integer;
begin
  Result := True;
  #if AppGuard == 1
  Elapsed := 0;
  while AnyTargetProcess and (Elapsed < MaxMs) do
  begin
    Sleep(300);
    Elapsed := Elapsed + 300;
  end;
  Result := not AnyTargetProcess;
  #endif
end;

procedure EnsureAppClosed;
begin
  #if AppGuard == 1
  WasAppRunning := AnyTargetProcess;
  if not WasAppRunning then
  begin
    Log('[KBEA] app guard: KBEA not running, no close needed');
    Exit;
  end;
  Log('[KBEA] app guard: KBEA is running, closing gracefully');
  CloseTargetWindows;
  if not WaitForTargetExit(15000) then
  begin
    Log('[KBEA] app guard: graceful close timed out, force killing');
    KillTargetProcesses;
    WaitForTargetExit(5000);
  end
  else
    Log('[KBEA] app guard: app exited gracefully');
  #endif
end;

procedure RelaunchApp;
var
  Exe: string;
  R: Integer;
begin
  #if AppGuard == 1
  if not WasAppRunning then Exit;
  Exe := ExpandConstant('{app}\{#MyAppExeName}');
  if not FileExists(Exe) then Exit;
  Log('[KBEA] app guard: relaunching app after install');
  ShellExec('open', Exe, '', ExpandConstant('{app}'), SW_SHOW, ewNoWait, R);
  #endif
end;

function ShouldOfferRun: Boolean;
begin
  #if AppGuard == 1
  Result := not WasAppRunning;
  #else
  Result := True;
  #endif
end;

procedure RefreshEnvPage;
var
  S: string;
begin
  DetectNetRuntime;
  S := '环境检测结果' + NL +
       '------------------------------' + NL +
       '.NET 8 基础运行时 (NETCore)    : ' + YN(HasNetCore) + NL +
       '.NET 8 桌面运行时 (WPF/WinForms): ' + YN(HasDesktop) + NL +
       '.NET 8 ASP.NET Core 运行时      : ' + YN(HasAspNet) + NL +
       NL +
       '轻量版(light)：~36 MB，需要上面三项齐全。' + NL +
       '绿色版(portable)：~350 MB，自带全部运行时，任何 Windows 10/11 x64 均可运行。' + NL;
  #if NetBootstrap == 1
  S := S + '注：缺少的运行时可由安装包内置官方安装器自动补齐（下一步引导，需管理员确认）。' + NL;
  #endif
  #if AutoUpdate == 1
  if HasOldInstall then
    S := S + '检测到已安装旧版本：' + OldVersion + NL +
             '本次将自动更新到 ' + '{#MyAppVersion}' + '：静默卸载旧版、清理旧程序文件，' + NL +
             '程序安装到独立目录，用户配置（%APPDATA%\KBEA）完整保留。' + NL + NL;
  #endif
  S := S + NL + '结论：' + NetSummary();
  EnvMemo.Lines.Text := S;
  if Assigned(NetStatusLabel) then
  begin
    NetStatusLabel.Caption := NetSummary();
    if NetAllPresent then
      NetStatusLabel.Font.Color := clGreen
    else
      NetStatusLabel.Font.Color := clMaroon;
  end;
  if Assigned(SlimRadio) and (not DefaultEditionSet) then
  begin
    DefaultEditionSet := True;
    #if NetBootstrap == 1
    { With bootstrap, slim is valid even when runtimes are missing. }
    SlimRadio.Checked := True;
    #else
    if not NetAllPresent then
      PortableRadio.Checked := True
    else
      SlimRadio.Checked := True;
    #endif
  end;
end;

procedure CreateEditionPage;
begin
  EditionPage := CreateCustomPage(wpWelcome, '选择安装版本', '请选择要安装的版本：');
  SlimRadio := TRadioButton.Create(WizardForm);
  SlimRadio.Parent := EditionPage.Surface;
  SlimRadio.Caption := '轻量版 (light) - 约 36 MB，需要系统已装 .NET 8 运行时';
  SlimRadio.Left := 16; SlimRadio.Top := 24; SlimRadio.Width := EditionPage.SurfaceWidth - 32; SlimRadio.Height := 24;
  PortableRadio := TRadioButton.Create(WizardForm);
  PortableRadio.Parent := EditionPage.Surface;
  PortableRadio.Caption := '绿色版 (portable) - 约 150 MB，自带运行时，无需 .NET';
  PortableRadio.Left := 16; PortableRadio.Top := 56; PortableRadio.Width := EditionPage.SurfaceWidth - 32; PortableRadio.Height := 24;
end;

procedure CreateEnvPage;
begin
  EnvPage := CreateCustomPage(wpSelectDir, '环境检测', '安装程序正在检测目标环境：');
  EnvMemo := TMemo.Create(WizardForm);
  EnvMemo.Parent := EnvPage.Surface;
  EnvMemo.Left := 10; EnvMemo.Top := 10;
  EnvMemo.Width := EnvPage.SurfaceWidth - 20; EnvMemo.Height := 150;
  EnvMemo.ReadOnly := True;
  EnvMemo.ScrollBars := ssVertical;
  EnvMemo.WordWrap := True;
  NetStatusLabel := TLabel.Create(WizardForm);
  NetStatusLabel.Parent := EnvPage.Surface;
  NetStatusLabel.Left := 10; NetStatusLabel.Top := 170;
  NetStatusLabel.Width := EnvPage.SurfaceWidth - 20; NetStatusLabel.Height := 48;
  NetStatusLabel.WordWrap := True;
  NetStatusLabel.Font.Style := [fsBold];
end;

procedure CreateNetPage;
begin
  NetPage := CreateCustomPage(EnvPage.ID, '安装 .NET 8 运行时', '安装包已内置官方运行时安装器');
  NetInfoLabel := TLabel.Create(WizardForm);
  NetInfoLabel.Parent := NetPage.Surface;
  NetInfoLabel.Left := 16; NetInfoLabel.Top := 16;
  NetInfoLabel.Width := NetPage.SurfaceWidth - 32; NetInfoLabel.Height := 150;
  NetInfoLabel.WordWrap := True;
  NetInstallCheck := TCheckBox.Create(WizardForm);
  NetInstallCheck.Parent := NetPage.Surface;
  NetInstallCheck.Left := 16; NetInstallCheck.Top := 180;
  NetInstallCheck.Width := NetPage.SurfaceWidth - 32; NetInstallCheck.Height := 60;
  NetInstallCheck.Checked := True;
end;

procedure RefreshNetPage;
var
  S: string;
begin
  if not Assigned(NetInfoLabel) then Exit;
  S := '环境检测发现以下 .NET 8 运行时缺失，轻量版需要它们才能启动：' + NL + NL;
  if not HasNetCore  then S := S + '  [缺失] .NET 8 基础运行时 (NETCore)' + NL;
  if not HasDesktop then S := S + '  [缺失] .NET 8 桌面运行时 (WPF/WinForms)' + NL;
  if not HasAspNet  then S := S + '  [缺失] .NET 8 ASP.NET Core 运行时' + NL;
  S := S + NL +
    '安装包已内置微软官方离线安装器（约 66 MB，已签名）。' + NL +
    '安装时将弹出一次 Windows 用户账户控制（UAC）窗口，发布者为 Microsoft Corporation。' + NL +
    '全部为静默安装，只需在 UAC 窗口点"是"。' + NL + NL +
    '若取消 UAC 或安装失败，程序会自动改用绿色版（自带运行时）继续安装，不会中断。';
  NetInfoLabel.Caption := S;
  NetInstallCheck.Caption := '确认安装以上缺失的 .NET 8 运行时（推荐）' + NL +
    '取消勾选则直接使用绿色版。';
end;

procedure CreateCertPage;
begin
  CertPage := CreateCustomPage(wpReady, '安装签名证书', '临时步骤 - 使用正式签名后可移除');
  CertCheck := TCheckBox.Create(WizardForm);
  CertCheck.Parent := CertPage.Surface;
  CertCheck.Caption := '安装 "7zThinking 根证书" 到当前用户（推荐）' + NL +
    '勾选后，安装文件解压前会先静默导入公钥证书。' + NL +
    '仅导入公钥，不含私钥；用于让 Windows 信任 KBEA 的代码签名。' + NL +
    '正式签名证书接入后可取消此步骤。';
  CertCheck.Left := 16; CertCheck.Top := 24;
  CertCheck.Width := CertPage.SurfaceWidth - 32; CertCheck.Height := 96;
  CertCheck.Checked := True;
end;

procedure InitializeWizard;
begin
  ForcePortable := False;
  DefaultEditionSet := False;
  DetectOldInstall;
  CreateEditionPage;
  CreateEnvPage;
  #if NetBootstrap == 1
  CreateNetPage;
  #endif
  #if CertEnabled == 1
  CreateCertPage;
  #endif
  RefreshEnvPage;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = EnvPage.ID) or (CurPageID = EditionPage.ID) then
    RefreshEnvPage;
  #if NetBootstrap == 1
  if CurPageID = NetPage.ID then RefreshNetPage;
  #endif
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  #if NetBootstrap == 1
  if PageID = NetPage.ID then
    Result := (not IsSlimSelected) or NetAllPresent;
  #endif
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  #if NetBootstrap == 0
  if (CurPageID = EditionPage.ID) and IsSlimSelected and (not NetAllPresent) then
  begin
    if MsgBox('检测到系统缺少轻量版所需的 .NET 8 运行时。' + NL +
              '继续安装轻量版将无法启动程序。' + NL + NL +
              '是否改为安装绿色版（自带运行时）？' + NL +
              '选"是"=改用绿色版，选"否"=仍安装轻量版（不推荐）。',
              mbConfirmation, MB_YESNO) = IDYES then
      PortableRadio.Checked := True;
  end;
  #endif
  #if NetBootstrap == 1
  { If user unchecks runtime consent on NetPage, switch to portable. }
  if (CurPageID = NetPage.ID) and (not NetInstallCheck.Checked) then
    PortableRadio.Checked := True;
  #endif
end;

procedure RunCertInstall;
var
  Cmd, Cer, ResultCode: string;
  R: Integer;
begin
  #if CertEnabled == 1
  if (not Assigned(CertCheck)) or (not CertCheck.Checked) then Exit;
  ExtractTemporaryFile('import-cert-silent.cmd');
  ExtractTemporaryFile('7zThinking-Root-CA.cer');
  Cmd := ExpandConstant('{tmp}\import-cert-silent.cmd');
  Cer := ExpandConstant('{tmp}\7zThinking-Root-CA.cer');
  if Exec(Cmd, '"' + Cer + '"', '', SW_HIDE, ewWaitUntilTerminated, R) then
  begin
    if R = 0 then
      Log('[KBEA] cert import OK')
    else
      MsgBox('证书导入未成功（退出码 ' + IntToStr(R) + '），安装将继续。' + NL +
             '程序可能仍可运行，但签名不受信任。', mbError, MB_OK);
  end
  else
    MsgBox('无法执行证书导入脚本，安装将继续。', mbError, MB_OK);
  #endif
end;

function IsUserDataRel(const Rel: string): Boolean;
var
  N, First, Leaf: string;
  Dirs, Files: array of string;
  I: Integer;
begin
  N := Rel;
  StringChangeEx(N, '/', '\', True);
  First := N;
  if Pos('\', First) > 0 then First := Copy(First, 1, Pos('\', First) - 1);
  Leaf := ExtractFileName(N);
  Dirs := ['teams', 'remote-spaces', 'plugins', 'models', 'TeamIndex', 'TeamSpaces', 'Update'];
  Files := ['workspaces.json', 'profile.json', 'metadata-jobs.db',
            'service-status.json', 'about-stars.json'];
  Result := False;
  for I := 0 to High(Dirs) do
    if CompareText(First, Dirs[I]) = 0 then begin Result := True; Exit; end;
  for I := 0 to High(Files) do
    if CompareText(Leaf, Files[I]) = 0 then begin Result := True; Exit; end;
  { Never delete the installer/updater payloads a user may keep in the app dir.
    Covers KBEA-Setup-*.exe, KBEA-*.zip and any *.zip (auto-update downloads). }
  if CompareText(ExtractFileExt(Leaf), '.zip') = 0 then begin Result := True; Exit; end;
  if Pos('KBEA-Setup-', Leaf) = 1 then begin Result := True; Exit; end;
end;

procedure CleanOldProgramFiles;
var
  Manifest, Rel, Target, Base: string;
  List: TStringList;
  I, Removed: Integer;
begin
  { Inline Pascal cleanup - no PowerShell child process (avoids AV/sandbox
    blocking installer->powershell->delete chains). Remove only manifest-listed
    files, never user-data names. }
  if (OldInstallDir = '') then Exit;
  if not DirExists(OldInstallDir) then Exit;
  if CompareText(RemoveBackslash(ExpandConstant('{app}')),
                 RemoveBackslash(OldInstallDir)) = 0 then Exit;
  ExtractTemporaryFile('program-manifest.txt');
  Manifest := ExpandConstant('{tmp}\program-manifest.txt');
  Base := RemoveBackslash(OldInstallDir);
  List := TStringList.Create;
  try
    List.LoadFromFile(Manifest);
    Removed := 0;
    for I := 0 to List.Count - 1 do
    begin
      Rel := Trim(List.Strings[I]);
      if (Rel = '') or IsUserDataRel(Rel) then Continue;
      StringChangeEx(Rel, '/', '\', True);
      Target := Base + '\' + Rel;
      if FileExists(Target) then
      begin
        try
          if DeleteFile(Target) then Inc(Removed);
        except
          Log('[KBEA] skip locked file: ' + Rel);
        end;
      end;
    end;
    Log('[KBEA] old-dir cleanup: removed=' + IntToStr(Removed) + ' files');
  finally
    List.Free;
  end;
end;

procedure UninstallOldVersion;
var
  DeskLnk, GroupLnk: string;
begin
  #if AutoUpdate == 1
  if not HasOldInstall then Exit;
  { IMPORTANT: do NOT run the old unins000.exe. Old builds installed into the
    user-data dir (%APPDATA%\KBEA); their uninstaller may remove the whole tree
    (filesandordirs), destroying workspaces.json/teams/etc. Instead we clear
    the registration and shortcuts ourselves, then clean only known program
    files via manifest (CleanOldProgramFiles). }
  Log('[KBEA] upgrade from ' + OldVersion + ': clearing old registration (not running old uninstaller)');
  RegDeleteKeyIncludingSubkeys(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{2BD64181-40F9-4227-B32C-9369121CEBEC}_is1');
  DeskLnk := ExpandConstant('{autodesktop}\{#MyAppName}.lnk');
  GroupLnk := ExpandConstant('{group}\{#MyAppName}.lnk');
  if FileExists(DeskLnk) then DeleteFile(DeskLnk);
  if FileExists(GroupLnk) then DeleteFile(GroupLnk);
  Log('[KBEA] old registration/shortcuts cleared');
  { Clean orphaned program files from the old dir, preserving user data. }
  CleanOldProgramFiles;
  #endif
end;

procedure InstallNetRuntime;
var
  Exe, Params: string;
  R, DesktopCode, AspCode: Integer;
  DesktopOK, AspOK, Launched: Boolean;
begin
  #if NetBootstrap == 1
  { Only needed for the slim edition when runtimes are missing and user consented. }
  if (not IsSlimSelected) or NetAllPresent then Exit;
  { Silent install cannot show UAC: fall back to portable without elevation. }
  if WizardSilent then
  begin
    Log('[KBEA] silent install with missing runtimes: using portable (no elevation)');
    ForcePortable := True;
    Exit;
  end;
  if (not Assigned(NetInstallCheck)) or (not NetInstallCheck.Checked) then
  begin
    Log('[KBEA] runtime install declined by user, using portable');
    ForcePortable := True;
    Exit;
  end;

  DesktopOK := True;
  AspOK := True;

  if not HasDesktop then
  begin
    ExtractTemporaryFile('KBEA-Runtime-WindowsDesktop.exe');
    Exe := ExpandConstant('{tmp}\KBEA-Runtime-WindowsDesktop.exe');
    Params := '/install /quiet /norestart';
    Log('[KBEA] installing WindowsDesktop runtime (elevated)');
    Launched := ShellExec('runas', Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, DesktopCode);
    DesktopOK := Launched and ((DesktopCode = 0) or (DesktopCode = 3010));
    Log('[KBEA] WindowsDesktop runtime: launched=' + YN(Launched) + ' code=' + IntToStr(DesktopCode) + ' ok=' + YN(DesktopOK));
  end;

  if not HasAspNet then
  begin
    ExtractTemporaryFile('KBEA-Runtime-AspNetCore.exe');
    Exe := ExpandConstant('{tmp}\KBEA-Runtime-AspNetCore.exe');
    Params := '/install /quiet /norestart';
    Log('[KBEA] installing AspNetCore runtime (elevated)');
    Launched := ShellExec('runas', Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, AspCode);
    AspOK := Launched and ((AspCode = 0) or (AspCode = 3010));
    Log('[KBEA] AspNetCore runtime: launched=' + YN(Launched) + ' code=' + IntToStr(AspCode) + ' ok=' + YN(AspOK));
  end;

  if DesktopOK and AspOK then
    Log('[KBEA] runtime bootstrap OK, keeping slim edition')
  else
  begin
    Log('[KBEA] runtime bootstrap FAILED, falling back to portable edition');
    ForcePortable := True;
  end;
  #endif
end;

procedure ExtractPayload;
var
  Zip, Dest, Ps, PsArgs, Script: string;
  R: Integer;
begin
  ExtractTemporaryFile('extract-zip.ps1');
  Script := ExpandConstant('{tmp}\extract-zip.ps1');
  if IsSlimSelected and (not ForcePortable) then
  begin
    ExtractTemporaryFile('KBEA-Slim.zip');
    Zip := ExpandConstant('{tmp}\KBEA-Slim.zip');
  end
  else
  begin
    ExtractTemporaryFile('KBEA-Portable.zip');
    Zip := ExpandConstant('{tmp}\KBEA-Portable.zip');
  end;
  { No trailing backslash: a quoted path ending in backslash breaks argv parsing.
    extract-zip.ps1 normalizes the path itself. }
  Dest := ExpandConstant('{app}');
  Ps := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  if not FileExists(Ps) then Ps := 'powershell.exe';
  PsArgs := '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" -Zip "' + Zip + '" -Dest "' + Dest + '"';
  if Exec(Ps, PsArgs, '', SW_HIDE, ewWaitUntilTerminated, R) then
  begin
    if R <> 0 then
      RaiseException('解压程序文件失败（退出码 ' + IntToStr(R) + '）。安装已中止。');
  end
  else
    RaiseException('无法启动 PowerShell 解压程序文件。安装已中止。');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    Log('[KBEA] step 0: close running app (if any)');
    EnsureAppClosed;
    Log('[KBEA] step 1: uninstall old version (if present)');
    UninstallOldVersion;
    Log('[KBEA] step 2: certificate import (independent)');
    RunCertInstall;
    Log('[KBEA] step 3: .NET runtime bootstrap (if needed)');
    InstallNetRuntime;
    Log('[KBEA] step 4: extract payload');
    ExtractPayload;
  end;
  #if AppGuard == 1
  if CurStep = ssDone then
    RelaunchApp;
  #endif
end;
