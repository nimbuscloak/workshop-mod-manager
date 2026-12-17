#ifndef PayloadDir
  #error Supply the self-contained win-x64 publish directory as /DPayloadDir
#endif
#ifndef AppRelease
  #error Supply the release version as /DAppRelease
#endif
#ifndef SetupOutput
  #error Supply the output directory as /DSetupOutput
#endif
#ifndef AppKey
  #define AppKey "WorkshopModManager"
#endif
#ifndef ConfigKey
  #define ConfigKey "Software\WorkshopModManager"
#endif

[Setup]
AppId={#AppKey}
AppName=工坊 Mod 管理器
AppVersion={#AppRelease}
VersionInfoVersion={#AppRelease}.0
DefaultDirName={localappdata}\Programs\WorkshopModManager
OutputDir={#SetupOutput}
OutputBaseFilename=WorkshopModManager-Setup-x64
PrivilegesRequired=lowest
Uninstallable=not IsolatedCheck
CreateUninstallRegKey=not IsolatedCheck
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableDirPage=no
AppendDefaultDirName=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableReadyMemo=no
DisableFinishedPage=no
UninstallDisplayIcon={app}\WorkshopModManager.exe
AppMutex=Local\WorkshopModManager.01
SetupLogging=yes
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\工坊 Mod 管理器"; Filename: "{app}\WorkshopModManager.exe"; Check: CreateProgramIcon

[Run]
Filename: "{app}\WorkshopModManager.exe"; Parameters: "{code:LaunchArguments}"; Description: "打开工坊 Mod 管理器"; Flags: nowait postinstall skipifsilent; Check: not IsolatedCheck

[Code]
const
  FolderLabel = 'WorkshopModManager';
  KeyName = '{#ConfigKey}';
  FileAttributeReparsePoint = $400;
  InvalidAttributes = $FFFFFFFF;
var
  DataPage: TInputDirWizardPage;
  FinalDataText: TNewStaticText;
  OriginalProgram, OriginalData, FinalData, UpgradeChoice, PathError: String;

function GetAttrs(lpFileName: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function DriveType(lpRootPathName: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';

function CurrentPid(): Cardinal;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function TickCount(): Cardinal;
  external 'GetTickCount@kernel32.dll stdcall';
function CreateProbe(lpFileName: String; access, share: Cardinal; security: LongWord;
  disposition, flags: Cardinal; template: LongWord): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseProbe(handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsolatedCheck(): Boolean;
begin
  Result := ExpandConstant('{param:ISOLATEDCHECK|0}') = '1';
end;

function CreateProgramIcon(): Boolean;
begin
  Result := not IsolatedCheck and ('{#AppKey}' = 'WorkshopModManager');
end;

function Same(const L, R: String): Boolean;
begin
  Result := CompareText(L, R) = 0;
end;

function ContainsPath(const Base, Candidate: String): Boolean;
begin
  Result := Same(Base, Candidate) or (Pos(Lowercase(AddBackslash(Base)), Lowercase(Candidate)) = 1);
end;

function Overlap(const A, B: String): Boolean;
begin
  Result := ContainsPath(A, B) or ContainsPath(B, A);
end;

function ScopedFolder(const Raw: String): String;
var
  P: String;
begin
  P := RemoveBackslashUnlessRoot(Trim(Raw));
  if Same(ExtractFileName(P), FolderLabel) then Result := P
  else Result := AddBackslash(P) + FolderLabel;
end;

function ProgramRoot(const Raw: String): String;
begin
  if (OriginalProgram <> '') and Same(RemoveBackslashUnlessRoot(Trim(Raw)), OriginalProgram) then
    Result := OriginalProgram
  else Result := ScopedFolder(Raw);
end;

function DataRoot(const Raw: String): String;
begin
  if (OriginalData <> '') and Same(RemoveBackslashUnlessRoot(Trim(Raw)), OriginalData) then
    Result := OriginalData
  else Result := ScopedFolder(Raw);
end;

function PathProblem(const P: String): String;
var
  Root, Dir, Parent: String;
  Attr, Disk: Cardinal;
begin
  Result := '';
  if (Length(P) < 4) or (Copy(P, 2, 2) <> ':\') or (Pos(':', Copy(P, 4, Length(P))) <> 0) then begin
    Result := '请选择本机磁盘的完整目录。'; exit;
  end;
  Root := Copy(P, 1, 3);
  Disk := DriveType(Root);
  if (Disk <> 2) and (Disk <> 3) and (Disk <> 6) then begin
    Result := '请选择可写的本机磁盘，不支持网络位置。'; exit;
  end;
  if (Pos('\steamapps\', Lowercase(AddBackslash(P))) > 0) or
     Overlap(RemoveBackslashUnlessRoot(ExpandConstant('{win}')), P) then begin
    Result := '不能选择 Windows 或 Steam 游戏目录。'; exit;
  end;
  Dir := P;
  repeat
    if Same(ExtractFileName(Dir), '.') or Same(ExtractFileName(Dir), '..') or
      ((Dir <> Root) and ((Copy(Dir, Length(Dir), 1) = '.') or (Copy(Dir, Length(Dir), 1) = ' '))) then begin
      Result := '目录名称不能以点或空格结尾。'; exit;
    end;
    Attr := GetAttrs(Dir);
    if (Attr <> InvalidAttributes) and ((Attr and FileAttributeReparsePoint) <> 0) then begin
      Result := '不能使用链接、挂载点或重定向目录：' + Dir; exit;
    end;
    if FileExists(Dir) then begin
      Result := '路径与已有文件重名：' + Dir; exit;
    end;
    Parent := RemoveBackslashUnlessRoot(ExtractFileDir(Dir));
    if Same(Parent, Dir) or (Length(Parent) < 3) then exit;
    Dir := Parent;
  until False;
end;

#ifdef ProofRoot
function LabPath(const P: String): Boolean;
begin
  Result := (P <> '') and (PathProblem(P) = '') and
    (Pos(Lowercase(AddBackslash('{#ProofRoot}')), Lowercase(P)) = 1);
end;

function LabIdentity(): Boolean;
begin
  Result := ((Pos('WorkshopModManager.Verify.', '{#AppKey}') = 1) or
    (Pos('WorkshopModManager.Verify0108.', '{#AppKey}') = 1)) and
    ('{#ConfigKey}' = 'Software\' + '{#AppKey}');
end;

function InitializeUninstall(): Boolean;
begin
  Result := LabIdentity() and LabPath(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
end;
#endif

function InitializeSetup(): Boolean;
#ifdef ProofRoot
var
  Legacy: String;
#endif
begin
#ifdef ProofRoot
  Legacy := ExpandConstant('{param:TESTLEGACYROOT|}');
  Result := LabIdentity() and DirExists('{#ProofRoot}') and
    (ExpandConstant('{param:LABTOKEN|}') = '{#ProofToken}') and not IsolatedCheck and
    LabPath(ExpandConstant('{param:DIR|}')) and LabPath(ExpandConstant('{param:DATAPARENT|}')) and
    ((Legacy = '') or LabPath(Legacy));
  if Result then begin
    Log('Independent laboratory setup {#AppKey} accepted exact inputs.');
    Log('Lab received DIR: ' + ExpandConstant('{param:DIR|}'));
    Log('Lab received DATAPARENT: ' + ExpandConstant('{param:DATAPARENT|}'));
  end else Log('Independent laboratory setup {#AppKey} rejected unsafe or missing inputs.');
#else
  { An alternate AppId must be explicitly compiled and bound to a laboratory root. }
  Result := ('{#AppKey}' = 'WorkshopModManager') and ('{#ConfigKey}' = 'Software\WorkshopModManager');
#endif
end;

function IsEmptyDir(const P: String): Boolean;
var
  F: TFindRec;
begin
  Result := True;
  if FindFirst(AddBackslash(P) + '*', F) then
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') then begin Result := False; exit; end;
    until not FindNext(F);
  finally FindClose(F); end;
end;

procedure UpdateDataPreview(Sender: TObject);
var
  Text, Folder, ProgramPath: String;
begin
  Folder := DataRoot(DataPage.Values[0]);
  ProgramPath := ProgramRoot(WizardDirValue);
  Text := '程序：' + ProgramPath + #13#10 + '数据：' + Folder;
  if (OriginalData <> '') and not Same(Folder, OriginalData) then
    Text := Text + #13#10 + '已有数据不会搬动。打开程序时选择迁移、仅切换或取消。';
  FinalDataText.Caption := Text;
end;

procedure InitializeWizard();
var
  Parent, Candidate, Legacy: String;
begin
  OriginalData := '';
  OriginalProgram := '';
  if not IsolatedCheck then
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppKey}_is1',
      'InstallLocation', OriginalProgram) then
      OriginalProgram := RemoveBackslashUnlessRoot(OriginalProgram)
    else OriginalProgram := '';
  if IsolatedCheck or ('{#AppKey}' <> 'WorkshopModManager') then begin
    Legacy := ExpandConstant('{param:TESTLEGACYROOT|}');
    Candidate := AddBackslash(ExtractFileDir(WizardDirValue)) + '隔离数据测试';
  end else begin
    Legacy := ExpandConstant('{localappdata}\WorkshopModManager');
    Candidate := ExpandConstant('{localappdata}');
  end;
  if not IsolatedCheck then
    if not RegQueryStringValue(HKCU, KeyName, 'DataRoot', OriginalData) then OriginalData := '';
  if (OriginalData = '') and (Legacy <> '') and DirExists(Legacy) and not IsEmptyDir(Legacy) then
    OriginalData := Legacy;
  if OriginalData <> '' then begin OriginalData := RemoveBackslashUnlessRoot(OriginalData); Candidate := OriginalData; end;
  Parent := ExpandConstant('{param:DATAPARENT|}');
  if Parent = '' then Parent := Candidate;
  DataPage := CreateInputDirPage(wpSelectDir, '选择数据存储位置', '数据与程序分开，卸载不删除数据',
    '请选择数据目录的上一级文件夹。若名称不是 WorkshopModManager，安装程序会自动添加该子文件夹。', False, '');
  DataPage.Add('数据父目录：');
  DataPage.Values[0] := Parent;
  FinalDataText := TNewStaticText.Create(DataPage);
  FinalDataText.Parent := DataPage.Surface;
  FinalDataText.Top := DataPage.Edits[0].Top + DataPage.Edits[0].Height + ScaleY(14);
  FinalDataText.Left := 0;
  FinalDataText.AutoSize := False;
  FinalDataText.WordWrap := True;
  FinalDataText.Width := DataPage.SurfaceWidth;
  FinalDataText.Height := ScaleY(92);
  DataPage.Edits[0].OnChange := @UpdateDataPreview;
  WizardForm.DirEdit.Text := ProgramRoot(WizardDirValue);
  WizardForm.SelectDirLabel.Caption := '请选择安装父目录。安装程序会创建专用子文件夹 WorkshopModManager。';
  UpdateDataPreview(nil);
end;

function CheckPaths(): String;
var
  Programs, Target: String;
begin
  Programs := ProgramRoot(WizardDirValue);
  Target := DataRoot(DataPage.Values[0]);
#ifdef ProofRoot
  if not LabIdentity() or not LabPath(Programs) or not LabPath(Target) or
     ((OriginalProgram <> '') and not LabPath(OriginalProgram)) or
     ((OriginalData <> '') and not LabPath(OriginalData)) then begin
    Result := '隔离模式禁止写入已验证的实验目录之外。'; exit;
  end;
#endif
  Result := PathProblem(Programs);
  if Result <> '' then exit;
  Result := PathProblem(Target);
  if Result <> '' then exit;
  if Overlap(Programs, Target) or ((OriginalData <> '') and Overlap(Programs, OriginalData)) then begin
    Result := '程序目录与数据目录必须分开，不能互相包含。'; exit;
  end;
  if DirExists(Programs) and not FileExists(AddBackslash(Programs) + 'WorkshopModManager.exe') and
     not IsEmptyDir(Programs) then begin
    Result := '程序目录已有其他文件。请选择一个空目录或本程序原来的安装位置。'; exit;
  end;
  if (OriginalData = '') and DirExists(Target) and not IsEmptyDir(Target) and
     not FileExists(AddBackslash(Target) + 'app-version') then begin
    Result := '目标不是空目录或本程序已有的数据目录。请选择另一个父目录。'; exit;
  end;
  WizardForm.DirEdit.Text := Programs;
  FinalData := Target;
  UpgradeChoice := '';
  if (OriginalData <> '') and not Same(OriginalData, FinalData) then UpgradeChoice := FinalData;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = DataPage.ID then UpdateDataPreview(nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpSelectDir then begin
    WizardForm.DirEdit.Text := ProgramRoot(WizardDirValue);
    PathError := PathProblem(WizardDirValue);
  end else if CurPageID = DataPage.ID then PathError := CheckPaths()
  else exit;
  Result := PathError = '';
  if not Result then MsgBox(PathError, mbError, MB_OK);
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := '安装程序：' + NewLine + Space + ProgramRoot(WizardDirValue) + NewLine + NewLine +
    '数据目录：' + NewLine + Space + DataRoot(DataPage.Values[0]);
  if UpgradeChoice <> '' then Result := Result + NewLine + NewLine +
    '已有数据将继续留在：' + NewLine + Space + OriginalData + NewLine + '打开程序后再决定是否迁移。';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Probe: String;
  Handle: THandle;
begin
  { A fresh unscoped silent install is never a fallback for malformed runner arguments. }
  if WizardSilent and ('{#AppKey}' = 'WorkshopModManager') and (not IsolatedCheck) and
     (OriginalProgram = '') and (ExpandConstant('{param:USEDEFAULTPATHS|0}') <> '1') and
     ((ExpandConstant('{param:DIR|}') = '') or (ExpandConstant('{param:DATAPARENT|}') = '')) then begin
    Result := '全新静默安装请明确提供 /DIR 和 /DATAPARENT，或使用 /USEDEFAULTPATHS=1，或打开图形向导。'; exit;
  end;
  Result := CheckPaths();
  if Result <> '' then exit;
  if (UpgradeChoice <> '') and WizardSilent then begin
    Result := '静默升级不会更改数据目录。请省略 /DATAPARENT，或使用图形安装后在程序中确认迁移。'; exit;
  end;
  if UpgradeChoice = '' then begin
    if not ForceDirectories(FinalData) then begin
      Result := '无法创建数据目录：' + FinalData; exit;
    end;
    Probe := AddBackslash(FinalData) + 'setup-write-' + IntToStr(CurrentPid()) + '-' + IntToStr(TickCount());
    { CREATE_NEW and DEL_ON_CLOSE: never truncate or remove a pre-existing filename. }
    Handle := CreateProbe(Probe, $40010000, 0, 0, 1, $04000100, 0);
    if Handle = -1 then begin Result := '数据目录不可写：' + FinalData; exit; end;
    CloseProbe(Handle);
  end;
  Log('WorkshopModManager program folder: ' + WizardDirValue);
  Log('WorkshopModManager selected data folder: ' + FinalData);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not IsolatedCheck and (UpgradeChoice = '') then
    if not RegWriteStringValue(HKCU, KeyName, 'DataRoot', FinalData) then
      RaiseException('无法保存数据目录。未删除任何数据，请重新运行安装程序。');
end;

function LaunchArguments(Param: String): String;
begin
  Result := '';
  if UpgradeChoice <> '' then Result := '--offer-data-root "' + UpgradeChoice + '"';
end;

