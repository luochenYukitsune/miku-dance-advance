; MDA v1: source preparation only. The complete formal editor is the only normal entry point.
; Derived structurally from Inno Setup's official Examples/Components.iss.
; https://github.com/jrsoftware/issrc/blob/main/Examples/Components.iss
; Inno Setup compiler license: https://github.com/jrsoftware/issrc/blob/main/license.txt
; -----------------------------------------------------------------------------
; Local MDA/Yukiori original additions and adaptations:
; Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
; (Subject to the retained upstream license and copyright terms above.)
#ifndef StageDir
  #error Supply StageDir using scripts/package-editor.ps1 after release acceptance.
#endif
#ifndef MdaVersion
  #error Supply MdaVersion.
#endif
#ifndef InstallerOutput
  #error Supply InstallerOutput under deliverables/Installer.
#endif
#if !FileExists(StageDir + "\package-manifest.json") || !FileExists(StageDir + "\release-acceptance.json")
  #error Staging manifest and completed release evidence are required.
#endif
#define ComponentManifest SourcePath + "\components.ini"
#define ClassicRuntimeDir StringChange(ReadIni(ComponentManifest, "Classic", "RuntimeDirectory", ""), "/", "\")
#define ClassicHostDir ReadIni(ComponentManifest, "Classic", "HostDirectory", "")
#define ClassicMarker ReadIni(ComponentManifest, "Classic", "RuntimeMarker", "")
#define ClassicHostAssembly ReadIni(ComponentManifest, "Classic", "HostAssembly", "")
#define ClassicHostDependencies ReadIni(ComponentManifest, "Classic", "HostDependencies", "")
#define ClassicRenderingAssembly ReadIni(ComponentManifest, "Classic", "RenderingAssembly", "")
#define MikuDanceStudioNotice StringChange(ReadIni(ComponentManifest, "Shared", "MikuDanceStudioNotice", ""), "/", "\")
#if ClassicHostDir == "" || ClassicRuntimeDir == "" || MikuDanceStudioNotice == ""
  #error Invalid installer component manifest.
#endif
#if !FileExists(StageDir + "\licenses\source\" + MikuDanceStudioNotice)
  #error Staging lacks the MikuDanceStudio license notice.
#endif
#if !FileExists(StageDir + "\tools\dxc\LICENSE-MS.txt")
  #error Staging lacks the DirectX Shader Compiler Microsoft license notice.
#endif
#if FileExists(StageDir + "\" + ClassicRuntimeDir + "\" + ClassicMarker)
  #if !FileExists(StageDir + "\" + ClassicHostDir + "\" + ClassicHostAssembly) || !FileExists(StageDir + "\" + ClassicHostDir + "\" + ClassicHostDependencies) || !FileExists(StageDir + "\" + ClassicHostDir + "\" + ClassicRenderingAssembly)
    #error Full staging lacks one or more Classic managed host files.
  #endif
  #define HasClassic
  #define EditorTypes "full custom"
#else
  #if DirExists(StageDir + "\" + ClassicRuntimeDir) || DirExists(StageDir + "\" + ClassicHostDir)
    #error Modern-only staging must not contain partial Classic components.
  #endif
  #define EditorTypes "full"
#endif

[Setup]
; Keep this ID and install scope stable across upgrades. Do not append a version to AppId.
AppId=MDA.MikuDanceAdvance
AppName=MDA (MikuDance Advance)
AppVersion={#MdaVersion}
; Fresh installs start on D:. UsePreviousAppDir below preserves an existing chosen location.
DefaultDirName=D:\MDA
; Keep the destination editor and Browse button available, including during upgrades.
DisableDirPage=no
DefaultGroupName=MDA
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0
UninstallDisplayIcon={app}\Mda.App.exe
SetupIconFile=..\src\Mda.App\Assets\Branding\mda.ico
OutputDir={#InstallerOutput}
OutputBaseFilename=MDA-{#MdaVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=yes
SetupMutex=MDA.MikuDanceAdvance.Setup
; Prior uninstall logs could unconditionally delete reclaimed registry keys and links.
UninstallLogMode=overwrite
UsePreviousTasks=yes
UsePreviousLanguage=yes
UsePreviousSetupType=yes
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
; Prefer the compiler translation when available. The fallback is from jrsoftware/issrc is-6_7_4.
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
#endif
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Types]
Name: "full"; Description: "MDA"
#ifdef HasClassic
Name: "custom"; Description: "{cm:CustomInstallType}"; Flags: iscustom
#endif

[Components]
Name: "editor"; Description: "{cm:SharedComponent}"; Types: {#EditorTypes}; Flags: fixed
Name: "d3d12"; Description: "{cm:ModernComponent}"; Types: {#EditorTypes}; Flags: fixed
#ifdef HasClassic
Name: "classic"; Description: "{cm:ClassicComponent}"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

Name: "associatepma"; Description: "{cm:associatepma}"; GroupDescription: "{cm:FileAssociations}"
Name: "associatepmc"; Description: "{cm:associatepmc}"; GroupDescription: "{cm:FileAssociations}"
Name: "associatepmm"; Description: "{cm:associatepmm}"; GroupDescription: "{cm:FileAssociations}"; Flags: unchecked
Name: "associatemodels"; Description: "{cm:associatemodels}"; GroupDescription: "{cm:FileAssociations}"; Flags: unchecked
Name: "associatemotions"; Description: "{cm:associatemotions}"; GroupDescription: "{cm:FileAssociations}"; Flags: unchecked
Name: "associateposes"; Description: "{cm:associateposes}"; GroupDescription: "{cm:FileAssociations}"; Flags: unchecked

[Files]
Source: "transfer.ps1"; Flags: dontcopy
Source: "components.ini"; Flags: dontcopy
Source: "..\scripts\installer-components.ps1"; Flags: dontcopy
Source: "{#StageDir}\package-manifest.json"; DestName: "mda-incoming.json"; Flags: dontcopy
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "Yukiori.Rendering.D3D12.dll,Yukiori.ViewOutput.D3D12.dll,mmd_mikktspace.dll,tools\dxc,tools\dxc\*,tools\upscaling,tools\upscaling\*,{#ClassicRuntimeDir},{#ClassicRuntimeDir}\*,{#ClassicHostDir},{#ClassicHostDir}\*"; Components: editor; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\Yukiori.Rendering.D3D12.dll"; DestDir: "{app}"; Components: d3d12; Flags: ignoreversion
Source: "{#StageDir}\Yukiori.ViewOutput.D3D12.dll"; DestDir: "{app}"; Components: d3d12; Flags: ignoreversion
Source: "{#StageDir}\mmd_mikktspace.dll"; DestDir: "{app}"; Components: d3d12; Flags: ignoreversion
Source: "{#StageDir}\tools\dxc\*"; DestDir: "{app}\tools\dxc"; Components: d3d12; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\tools\dxc\LICENSE-MS.txt"; DestName: "mda-d3d12-dxc-microsoft-license.txt"; Flags: dontcopy
#if DirExists(StageDir + "\tools\upscaling")
Source: "{#StageDir}\tools\upscaling\*"; DestDir: "{app}\tools\upscaling"; Components: d3d12; Flags: ignoreversion recursesubdirs createallsubdirs
#endif
#ifdef HasClassic
Source: "{#StageDir}\{#ClassicRuntimeDir}\*"; DestDir: "{app}\{#ClassicRuntimeDir}"; Components: classic; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\{#ClassicHostDir}\*"; DestDir: "{app}\{#ClassicHostDir}"; Components: classic; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\{#ClassicRuntimeDir}\licenses\Microsoft.DXSDK.D3DX\LICENSE.txt"; DestName: "mda-classic-microsoft-license.txt"; Flags: dontcopy
#endif

[Icons]
Name: "{group}\MDA"; Filename: "{app}\Mda.App.exe"; WorkingDir: "{app}"; AppUserModelID: "MDA.MikuDanceAdvance"; Flags: uninsneveruninstall; Check: CanWriteLink('{group}\MDA.lnk')
Name: "{autodesktop}\MDA"; Filename: "{app}\Mda.App.exe"; WorkingDir: "{app}"; AppUserModelID: "MDA.MikuDanceAdvance"; Tasks: desktopicon; Flags: uninsneveruninstall; Check: CanWriteLink('{autodesktop}\MDA.lnk')

[Run]
Filename: "{app}\Mda.App.exe"; Description: "{cm:LaunchProgram,MDA}"; Flags: nowait postinstall skipifsilent; Check: MayLaunch
Filename: "{code:DefaultAppsSettingsUri}"; Description: "{cm:OpenDefaultApps}"; Flags: shellexec nowait postinstall skipifsilent; Check: NeedsDefaultAppsSettings

; Personal files are managed below with an ownership marker and explicit uninstall
; consent. No wildcard [UninstallDelete] entry may remove a personal-data root.

[Messages]
english.SelectDirDesc=Where should the MDA program be installed?
english.SelectDirLabel3=This folder holds the MDA program. The next page lets you choose a separate location for settings, plugins, and recovery copies.
english.SelectComponentsLabel2=Shared files include the editor, runtime, and export tools. Engine sizes count only their additional files. Classic supports original MMD / MME effects.
english.SelectTasksLabel2=Select the file types to open with MDA. Unassigned types are associated automatically. If another app is the default, confirm your choice in Windows Settings after setup.
chinesesimplified.SelectDirDesc=MDA 程序安装到哪里？
chinesesimplified.SelectDirLabel3=这里保存 MDA 程序。下一页可单独选择设置、插件和自动恢复副本的保存位置。
chinesesimplified.SelectComponentsLabel2=公共组件包含编辑器、运行库和导出工具；引擎栏只计算各自新增的文件。传统引擎用于原版 MMD／MME 特效。
chinesesimplified.SelectTasksLabel2=勾选希望由 MDA 打开的文件类型。未指定默认应用的类型会自动关联；已有默认应用的类型可在安装完成后到 Windows 设置中更改。
japanese.SelectDirDesc=MDA プログラムのインストール先
japanese.SelectDirLabel3=MDA 本体を保存するフォルダーです。次のページで、設定・プラグイン・復元用コピーの保存先を別に選べます。
japanese.SelectComponentsLabel2=共通ファイルにはエディター、ランタイム、書き出しツールが含まれます。各エンジンのサイズは追加分です。従来エンジンは MMD / MME 用です。
japanese.SelectTasksLabel2=MDA で開くファイル形式を選んでください。既定のアプリがない形式は自動で関連付けられます。別のアプリが既定の場合は、インストール後に Windows の設定で変更できます。

[CustomMessages]
english.SharedComponent=Editor and shared files (includes FFmpeg)
english.ModernComponent=Modern rendering engine (Direct3D 12 and upscaling)
english.FileAssociations=File types to open with MDA
english.AssociationDescription=Create and edit MMD animation projects, models, motions, and poses.
english.OpenDefaultApps=Set MDA as default in Windows Settings
english.CustomInstallType=Choose components
english.associatepma=MDA Advance projects (.pma)
english.associatepmc=MDA Classic projects (.pmc)
english.associatepmm=MMD projects (.pmm)
english.associatemodels=MMD models (.pmx / .pmd)
english.associatemotions=MMD motions (.vmd)
english.associateposes=MMD poses (.vpd)
english.TransferFailed=Close MDA and retry with the same package, folder and components. Check the setup log for conflicting files, shortcuts or associations. Keep the backup folder intact.
english.UserDataTitle=Settings, plugins, and autosave
english.UserDataDescription=Choose a folder for MDA personal files, or keep the default.
english.UserDataPrompt=Settings, plugins, recovery copies, temporary files, and logs are kept here in separate folders. Settings are retained. Old plugins stay at their original location and must be adapted and rebuilt for API 3. Projects, source models, and exported videos stay where they are. You can keep the default location, or choose an MDA-only folder on another drive. Uninstall keeps these files by default.
english.UserDataLabel=Personal files folder:
english.UserDataInvalid=Choose a local folder outside the installation folder. Drive roots, network paths, redirected folders, and folders containing other files cannot be used. An existing MDA personal folder can be reused.
english.UserDataWriteFailed=MDA could not save the personal files location. Check the folder permissions and retry installation.
english.UserDataUninstallTitle=Keep your MDA personal files?
english.UserDataUninstallPrompt=This applies only to settings, plugins, autosave and recovery copies, temporary files, and logs in:%n%1%n%nProjects, original models, exported videos, and recovery copies in other folders are kept.
english.UserDataKeep=Keep personal files (default)
english.UserDataDelete=Delete personal files
english.UserDataCancel=Cancel uninstall
english.UserDataDeleteFailed=Some personal files could not be safely removed. Their location has been kept so that MDA can find them after reinstalling.
english.ThirdPartyLicenseTitle=Third-party proprietary runtime terms
english.ThirdPartyLicenseDescription=Modern rendering (Direct3D 12) bundles third-party proprietary runtimes.
english.ThirdPartyLicensePrompt=Includes Microsoft DXC (LICENSE-MS.txt below) and, when staged, Microsoft VC++ v14 Runtime, AMD FSR, and Intel XeSS (full notices under tools\dxc\ and tools\upscaling\licenses\). These proprietary runtimes stay outside MPL-2.0, apply to Windows only, and require terms protecting Microsoft and each vendor at least as much as below.
english.ThirdPartyLicenseAccept=I agree to the Microsoft DXC and bundled third-party runtime terms.
english.ThirdPartyLicenseRequired=Agree to the third-party proprietary runtime terms to install MDA.
chinesesimplified.UserDataTitle=设置、插件与自动保存
chinesesimplified.UserDataDescription=选择 MDA 个人文件夹，也可以保留默认位置。
chinesesimplified.UserDataPrompt=设置、插件、自动保存副本、临时文件和日志会分类保存在这里。保留已有设置。旧插件留在原处，须适配 API 3 并重新编译。工程、原始模型和导出视频留在原位置。通常直接使用默认位置即可；要放到其他磁盘，请选择一个 MDA 专用文件夹。卸载时默认保留这些文件。
chinesesimplified.UserDataLabel=个人文件保存位置：
chinesesimplified.UserDataInvalid=请选择安装目录以外的本地文件夹。不能使用磁盘根目录、网络路径、重定向文件夹或存有其他文件的目录。可以继续使用已有的 MDA 个人文件夹。
chinesesimplified.UserDataWriteFailed=无法保存 MDA 个人文件位置。请检查文件夹权限后重新安装。
chinesesimplified.UserDataUninstallTitle=保留 MDA 个人文件吗？
chinesesimplified.UserDataUninstallPrompt=此选择只影响以下位置中的设置、插件、自动保存与恢复副本、临时文件和日志：%n%1%n%n工程、原始模型、导出视频和其他文件夹中的恢复副本会保留。
chinesesimplified.UserDataKeep=保留个人文件（默认）
chinesesimplified.UserDataDelete=删除个人文件
chinesesimplified.UserDataCancel=取消卸载
chinesesimplified.UserDataDeleteFailed=部分个人文件无法安全删除。已保留其位置，重新安装后 MDA 仍可找到它们。
chinesesimplified.SharedComponent=编辑器与公共组件（含内置 FFmpeg）
chinesesimplified.ModernComponent=现代渲染引擎（Direct3D 12 与超分辨率）
chinesesimplified.FileAssociations=希望由 MDA 打开的文件类型
chinesesimplified.AssociationDescription=制作与编辑 MMD 动画工程、模型、动作和姿势。
chinesesimplified.OpenDefaultApps=在 Windows 设置中选择 MDA 为默认应用
chinesesimplified.CustomInstallType=自选安装组件
chinesesimplified.associatepma=MDA 现代工程（.pma）
chinesesimplified.associatepmc=MDA 传统工程（.pmc）
chinesesimplified.associatepmm=MMD 工程（.pmm）
chinesesimplified.associatemodels=MMD 模型（.pmx / .pmd）
chinesesimplified.associatemotions=MMD 动作（.vmd）
chinesesimplified.associateposes=MMD 姿势（.vpd）
chinesesimplified.TransferFailed=请关闭 MDA，使用同一安装包、目录和组件重试。请在安装日志中查看文件、快捷方式或关联冲突，保留备份目录。
chinesesimplified.ThirdPartyLicenseTitle=第三方专有运行库条款
chinesesimplified.ThirdPartyLicenseDescription=现代渲染引擎（Direct3D 12）随附第三方专有运行库。
chinesesimplified.ThirdPartyLicensePrompt=随附 Microsoft DXC（下文为 LICENSE-MS.txt 原文），装配超分时还包含 Microsoft VC++ v14 Runtime、AMD FSR 与 Intel XeSS（完整声明位于 tools\dxc\ 与 tools\upscaling\licenses\）。这些专有运行库不适用 MPL-2.0，仅限 Windows，须同意不低于下文条款的同等保护约束。
chinesesimplified.ThirdPartyLicenseAccept=我同意 Microsoft DXC 及随附第三方专有运行库条款。
chinesesimplified.ThirdPartyLicenseRequired=安装 MDA 需要同意第三方专有运行库条款。
japanese.SharedComponent=エディターと共通ファイル（FFmpeg を含む）
japanese.ModernComponent=モダンエンジン（Direct3D 12 とアップスケーリング）
japanese.FileAssociations=MDA で開くファイル形式
japanese.AssociationDescription=MMD アニメーションのプロジェクト、モデル、モーション、ポーズを制作・編集します。
japanese.OpenDefaultApps=Windows の「既定のアプリ」で MDA を選ぶ
japanese.CustomInstallType=コンポーネントを選択
japanese.associatepma=MDA モダンプロジェクト（.pma）
japanese.associatepmc=MDA 従来プロジェクト（.pmc）
japanese.associatepmm=MMD プロジェクト（.pmm）
japanese.associatemodels=MMD モデル（.pmx / .pmd）
japanese.associatemotions=MMD モーション（.vmd）
japanese.associateposes=MMD ポーズ（.vpd）
japanese.TransferFailed=MDA を終了し、同じパッケージ、フォルダー、コンポーネントで再試行してください。ファイル、ショートカット、関連付けの競合はログで確認し、バックアップは残してください。
japanese.UserDataTitle=設定・プラグイン・自動保存
japanese.UserDataDescription=MDA 個人ファイルの保存先です。既定の場所も使えます。
japanese.UserDataPrompt=設定、プラグイン、復元用コピー、一時ファイル、ログをここでフォルダー別に保存します。設定を保持します。旧プラグインは元の場所に残ります。API 3 への対応と再コンパイルが必要です。プロジェクト、元のモデル、書き出した動画は移動しません。通常は既定の場所で構いません。別のドライブを使う場合は MDA 専用フォルダーを選んでください。アンインストール時は既定で保持します。
japanese.UserDataLabel=個人ファイルのフォルダー：
japanese.UserDataInvalid=インストール先の外にあるローカルフォルダーを選択してください。ドライブのルート、ネットワークパス、リダイレクトされたフォルダー、他のファイルが入ったフォルダーは使用できません。既存の MDA 個人フォルダーは使用できます。
japanese.UserDataWriteFailed=MDA の個人ファイルの保存先を記録できませんでした。フォルダーのアクセス許可を確認して再インストールしてください。
japanese.UserDataUninstallTitle=MDA の個人ファイルを保持しますか？
japanese.UserDataUninstallPrompt=次の場所にある設定、プラグイン、自動保存と復元用コピー、一時ファイル、ログだけが対象です：%n%1%n%nプロジェクト、元のモデル、書き出した動画、他のフォルダーの復元用コピーは保持されます。
japanese.UserDataKeep=個人ファイルを保持（既定）
japanese.UserDataDelete=個人ファイルを削除
japanese.UserDataCancel=アンインストールを中止
japanese.UserDataDeleteFailed=一部の個人ファイルを安全に削除できませんでした。再インストール後に MDA が見つけられるよう、保存先の記録を保持しました。
japanese.ThirdPartyLicenseTitle=サードパーティ製プロプライエタリランタイム条項
japanese.ThirdPartyLicenseDescription=モダンエンジン（Direct3D 12）にはサードパーティ製プロプライエタリランタイムが含まれます。
japanese.ThirdPartyLicensePrompt=Microsoft DXC（下に LICENSE-MS.txt 原文を表示）および同梱時の Microsoft VC++ v14 Runtime、AMD FSR、Intel XeSS を含みます（全文は tools\dxc\・tools\upscaling\licenses\）。これらは MPL-2.0 対象外の Windows 専用ランタイムであり、下掲と同等以上の保護条件への同意が必要です。
japanese.ThirdPartyLicenseAccept=Microsoft DXC および同梱サードパーティ製ランタイム条項に同意します。
japanese.ThirdPartyLicenseRequired=MDA をインストールするには、サードパーティ製プロプライエタリランタイム条項への同意が必要です。

#ifdef HasClassic
english.ClassicComponent=Classic MMD / MME render engine (optional)
english.ClassicLicenseTitle=Classic component runtime license
english.ClassicLicenseDescription=The Classic component includes Microsoft.DXSDK.D3DX 9.29.952.8.
english.ClassicLicensePrompt=Read the Microsoft terms below. These runtime files retain their own license.
english.ClassicLicenseAccept=I accept the Microsoft runtime license terms.
english.ClassicLicenseRequired=Accept the Microsoft runtime license terms to install the Classic component.
chinesesimplified.ClassicComponent=传统 MMD / MME 渲染引擎（可选）
chinesesimplified.ClassicLicenseTitle=传统引擎运行库许可
chinesesimplified.ClassicLicenseDescription=传统引擎组件包含 Microsoft.DXSDK.D3DX 9.29.952.8。
chinesesimplified.ClassicLicensePrompt=请阅读下列 Microsoft 条款。运行库文件保留其独立许可。
chinesesimplified.ClassicLicenseAccept=我接受 Microsoft 运行库许可条款。
chinesesimplified.ClassicLicenseRequired=安装传统引擎组件需要接受 Microsoft 运行库许可条款。
japanese.ClassicComponent=従来の MMD / MME レンダリングエンジン（任意）
japanese.ClassicLicenseTitle=従来エンジンのランタイムライセンス
japanese.ClassicLicenseDescription=従来エンジンには Microsoft.DXSDK.D3DX 9.29.952.8 が含まれます。
japanese.ClassicLicensePrompt=以下の Microsoft の条項をお読みください。ランタイムには独自のライセンスが適用されます。
japanese.ClassicLicenseAccept=Microsoft ランタイムのライセンス条項に同意します。
japanese.ClassicLicenseRequired=従来エンジンをインストールするには、Microsoft ランタイムのライセンス条項への同意が必要です。

#endif

[Code]
const
  UserDataRegistryKey = 'Software\MDA\MikuDanceAdvance';
  UserDataMarkerName = '.mda-user-data.ini';
  UserDataAppId = 'MDA.MikuDanceAdvance';
  LegacyEditor = 'Mmd.Modern.App.exe';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#SetupSetting("AppId")}_is1';
  Classes = 'Software\Classes\';
  OpenVerb = '\shell\open\command';
  RegisteredApps = 'Software\RegisteredApplications';
  Capabilities = 'Software\MDA\MikuDanceAdvance\Capabilities';
  FriendlyName = 'MDA (MikuDance Advance)';
  CheckShell = 0;
  ApplyShell = 1;
  RemoveShell = 2;
  CP_UTF8 = 65001;
  MB_ERR_INVALID_CHARS = $00000008;

var
  UserDataPage: TInputDirWizardPage;
  OriginalUserDataRoot, OriginalPreviousUserDataRoot: String;
  DeletePersonalFiles: Boolean;
  PreviousEntry: String;
  Prepared, TransferComplete, AllowCurrent: Boolean;
  UninstallUserDataRoot: String;
  ThirdPartyLicensePage: TOutputMsgMemoWizardPage;
  ThirdPartyLicenseAccepted: TNewCheckBox;
#ifdef HasClassic
  ClassicLicensePage: TOutputMsgMemoWizardPage;
  ClassicLicenseAccepted: TNewCheckBox;
#endif

function UserDataGetFileAttributes(FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function MultiByteToWideChar(CodePage: Cardinal; dwFlags: Cardinal;
  lpMultiByteStr: AnsiString; cbMultiByte: Integer;
  lpWideCharStr: String; cchWideChar: Integer): Integer;
  external 'MultiByteToWideChar@kernel32.dll stdcall';

function DecodeUtf8(Value: AnsiString): String;
var
  Len: Integer;
begin
  Result := '';
  if Length(Value) = 0 then Exit;
  if (Length(Value) >= 3) and (Ord(Value[1]) = $EF) and (Ord(Value[2]) = $BB) and (Ord(Value[3]) = $BF) then
    Value := Copy(Value, 4, Length(Value) - 3);
  if Length(Value) = 0 then Exit;
  Len := MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, Value, Length(Value), '', 0);
  if Len <= 0 then
  begin
    Result := String(Value);
    Exit;
  end;
  SetLength(Result, Len);
  if MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, Value, Length(Value), Result, Len) <= 0 then
    Result := String(Value);
end;

function CreateRuntimeLicensePage(AfterID: Integer; TempFileName, LoadError,
  Title, Description, Prompt, AcceptCaption: String;
  var AcceptCheckBox: TNewCheckBox): TOutputMsgMemoWizardPage;
var
  LicenseText: AnsiString;
begin
  ExtractTemporaryFile(TempFileName);
  if not LoadStringFromFile(ExpandConstant('{tmp}\' + TempFileName), LicenseText) then
    RaiseException(LoadError);
  Result := CreateOutputMsgMemoPage(AfterID, Title, Description, Prompt, DecodeUtf8(LicenseText));
  Result.RichEditViewer.Height := Result.SurfaceHeight - Result.RichEditViewer.Top - ScaleY(44);
  AcceptCheckBox := TNewCheckBox.Create(Result);
  AcceptCheckBox.Parent := Result.Surface;
  AcceptCheckBox.Top := Result.SurfaceHeight - ScaleY(36);
  AcceptCheckBox.Width := Result.SurfaceWidth;
  AcceptCheckBox.Height := ScaleY(32);
  AcceptCheckBox.WordWrap := True;
  AcceptCheckBox.Caption := AcceptCaption;
end;

function HasFileAssociationTasks: Boolean;
begin
  Result := WizardIsTaskSelected('associatepma') or WizardIsTaskSelected('associatepmc') or
    WizardIsTaskSelected('associatepmm') or WizardIsTaskSelected('associatemodels') or
    WizardIsTaskSelected('associatemotions') or WizardIsTaskSelected('associateposes');
end;

function CanClaimUnassignedExtension(Extension: String): Boolean;
var
  Existing: String;
begin
  { Windows ignores an extension default whose ProgID is no longer registered.
    Repair that fallback as well as empty values. Explorer's UserChoice takes
    precedence over this registration and is managed by Windows. }
  Result := not RegQueryStringValue(HKCR, Extension, '', Existing) or
    (Existing = '') or not RegKeyExists(HKCR, Existing);
end;

function AssocQueryString(Flags, Kind: Cardinal; Association, Verb, Buffer: String;
  var Characters: Cardinal): Integer;
  external 'AssocQueryStringW@shlwapi.dll stdcall';

function NeedsDefaultConfirmation(Task, Extension: String): Boolean;
var
  Characters: Cardinal;
  Buffer: String;
begin
  Result := False;
  if not WizardIsTaskSelected(Task) then exit;
  { ASSOCSTR_EXECUTABLE for the effective open verb, including the user's choice. }
  Characters := 32768;
  SetLength(Buffer, Characters);
  Result := AssocQueryString(0, 2, Extension, 'open', Buffer, Characters) <> 0;
  if not Result then
    Result := CompareText(Copy(Buffer, 1, Characters - 1),
      ExpandConstant('{app}\Mda.App.exe')) <> 0;
end;

function NeedsDefaultAppsSettings: Boolean;
begin
  if not TransferComplete then
  begin
    Result := False;
    Exit;
  end;
  Result := NeedsDefaultConfirmation('associatepma', '.pma') or
    NeedsDefaultConfirmation('associatepmc', '.pmc') or
    NeedsDefaultConfirmation('associatepmm', '.pmm') or
    NeedsDefaultConfirmation('associatemodels', '.pmx') or
    NeedsDefaultConfirmation('associatemodels', '.pmd') or
    NeedsDefaultConfirmation('associatemotions', '.vmd') or
    NeedsDefaultConfirmation('associateposes', '.vpd');
end;

function DefaultAppsSettingsUri(Param: String): String;
var
  Version: TWindowsVersion;
begin
  Result := 'ms-settings:defaultapps';
  GetWindowsVersionEx(Version);
  { App-specific links are documented for Windows 11 with the April 2023 update
    or later. Windows 10 and older Windows 11 builds use the general page. }
  if (Version.Major > 10) or ((Version.Major = 10) and (Version.Build >= 22631)) then
    Result := Result + '?registeredAppUser=MDA.MikuDanceAdvance';
end;

function NormalizeUserDataPath(Value: String): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Value));
end;

function SameUserDataPath(Left, Right: String): Boolean;
begin
  Result := CompareText(NormalizeUserDataPath(Left), NormalizeUserDataPath(Right)) = 0;
end;

function PathsOverlap(Left, Right: String): Boolean;
var
  A, B: String;
begin
  A := AddBackslash(NormalizeUserDataPath(Left));
  B := AddBackslash(NormalizeUserDataPath(Right));
  Result := (CompareText(Copy(A, 1, Length(B)), B) = 0) or
    (CompareText(Copy(B, 1, Length(A)), A) = 0);
end;

function IsPlainLocalUserDataPath(Value: String): Boolean;
var
  I, ComponentStart: Integer;
  Component: String;
begin
  Result := False;
  Value := RemoveBackslashUnlessRoot(Value);
  { Exclude relative, UNC, device, drive-root and alternate-stream paths before
    normalization. Reject Win32 aliases such as trailing dots/spaces as well. }
  if (Length(Value) <= 3) or (Copy(Value, 2, 2) <> ':\') or
    (Pos(Uppercase(Copy(Value, 1, 1)), 'ABCDEFGHIJKLMNOPQRSTUVWXYZ') = 0) then
    Exit;
  ComponentStart := 4;
  for I := 4 to Length(Value) + 1 do
  begin
    if I <= Length(Value) then
      if (Ord(Value[I]) < 32) or (Pos(Value[I], '/:*?"<>|') > 0) then
        Exit;
    if (I > Length(Value)) or (Copy(Value, I, 1) = '\') then
    begin
      Component := Copy(Value, ComponentStart, I - ComponentStart);
      if (Component = '') or (Component = '.') or (Component = '..') or
        (Copy(Component, Length(Component), 1) = '.') or
        (Copy(Component, Length(Component), 1) = ' ') then
        Exit;
      ComponentStart := I + 1;
    end;
  end;
  Result := True;
end;

function HasNoUserDataReparsePoints(Value: String): Boolean;
var
  Current, Parent: String;
  Attributes: LongWord;
  ErrorCode: Integer;
begin
  Result := False;
  Current := NormalizeUserDataPath(Value);
  while Current <> '' do
  begin
    Attributes := UserDataGetFileAttributes(Current);
    if Attributes = $FFFFFFFF then
    begin
      ErrorCode := DLLGetLastError;
      if (ErrorCode <> 2) and (ErrorCode <> 3) then
        Exit;
    end
    else
      if (Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then
        Exit;
    Parent := ExtractFileDir(Current);
    if CompareText(Parent, Current) = 0 then
      Break;
    Current := Parent;
  end;
  Result := True;
end;

function HasUserDataMarker(Root: String): Boolean;
var
  Marker: String;
begin
  Marker := AddBackslash(Root) + UserDataMarkerName;
  Result := HasNoUserDataReparsePoints(Marker) and FileExists(Marker) and
    (GetIniString('MDA', 'AppId', '', Marker) = UserDataAppId) and
    (GetIniString('MDA', 'LayoutVersion', '', Marker) = '1');
end;

function UserDataDirectoryEmpty(Root: String): Boolean;
var
  Entry: TFindRec;
begin
  Result := True;
  if FindFirst(AddBackslash(Root) + '*', Entry) then
  begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then
        begin
          Result := False;
          Break;
        end;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
end;

function IsSafeUserDataCategory(Root, Category: String): Boolean;
var
  Path: String;
begin
  Path := AddBackslash(Root) + Category;
  Result := not FileExists(Path) and HasNoUserDataReparsePoints(Path);
end;

function IsValidUserDataRoot(Value, InstallDir: String): Boolean;
var
  Root, PreviousInstallDir, Marker: String;
begin
  Result := False;
  if not IsPlainLocalUserDataPath(Value) then
    Exit;
  Root := NormalizeUserDataPath(Value);
  if FileExists(Root) or not HasNoUserDataReparsePoints(Root) or
    PathsOverlap(Root, InstallDir) then
    Exit;
  if RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', PreviousInstallDir) and (PreviousInstallDir <> '') then
    if PathsOverlap(Root, PreviousInstallDir) then
      Exit;
  Marker := AddBackslash(Root) + UserDataMarkerName;
  if FileExists(Marker) or DirExists(Marker) then
  begin
    if not HasUserDataMarker(Root) then
      Exit;
  end
  else if DirExists(Root) and not UserDataDirectoryEmpty(Root) and
    not SameUserDataPath(Root, ExpandConstant('{localappdata}\MDA')) then
    Exit;
  { These are the only managed data categories. A junction here must not redirect
    either first-launch migration or a later explicit uninstall cleanup. }
  if not IsSafeUserDataCategory(Root, 'Config') or
    not IsSafeUserDataCategory(Root, 'Plugins') or
    not IsSafeUserDataCategory(Root, 'Plugins-v3') or
    not IsSafeUserDataCategory(Root, 'Recovery') or
    not IsSafeUserDataCategory(Root, 'Cache') or
    not IsSafeUserDataCategory(Root, 'Logs') then
    Exit;
  Result := True;
end;

procedure InitializeWizard;
begin
  OriginalUserDataRoot := ExpandConstant('{localappdata}\MDA');
  RegQueryStringValue(HKCU, UserDataRegistryKey, 'UserDataRoot', OriginalUserDataRoot);
  if OriginalUserDataRoot = '' then
    OriginalUserDataRoot := ExpandConstant('{localappdata}\MDA');
  RegQueryStringValue(HKCU, UserDataRegistryKey, 'PreviousUserDataRoot', OriginalPreviousUserDataRoot);
  { Official CodeDlg.iss: https://github.com/jrsoftware/issrc/blob/main/Examples/CodeDlg.iss }
  UserDataPage := CreateInputDirPage(wpSelectDir,
    CustomMessage('UserDataTitle'), CustomMessage('UserDataDescription'),
    CustomMessage('UserDataPrompt'), False, 'MDA');
  UserDataPage.Add(CustomMessage('UserDataLabel'));
  UserDataPage.Values[0] := ExpandConstant('{param:USERDATAROOT}');
  if UserDataPage.Values[0] = '' then
    UserDataPage.Values[0] := OriginalUserDataRoot;
  ThirdPartyLicensePage := CreateRuntimeLicensePage(wpSelectComponents,
    'mda-d3d12-dxc-microsoft-license.txt',
    'The third-party runtime license could not be read.',
    CustomMessage('ThirdPartyLicenseTitle'), CustomMessage('ThirdPartyLicenseDescription'),
    CustomMessage('ThirdPartyLicensePrompt'), CustomMessage('ThirdPartyLicenseAccept'),
    ThirdPartyLicenseAccepted);
#ifdef HasClassic
  ClassicLicensePage := CreateRuntimeLicensePage(ThirdPartyLicensePage.ID,
    'mda-classic-microsoft-license.txt',
    'The Classic runtime license could not be read.',
    CustomMessage('ClassicLicenseTitle'), CustomMessage('ClassicLicenseDescription'),
    CustomMessage('ClassicLicensePrompt'), CustomMessage('ClassicLicenseAccept'),
    ClassicLicenseAccepted);
#endif
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  { Silent installs acknowledge the same terms in PrepareToInstall. }
  if PageID = ThirdPartyLicensePage.ID then
    Result := WizardSilent or not WizardIsComponentSelected('d3d12');
#ifdef HasClassic
  if PageID = ClassicLicensePage.ID then
    Result := WizardSilent or not WizardIsComponentSelected('classic');
#endif
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = UserDataPage.ID then
  begin
    Result := IsValidUserDataRoot(UserDataPage.Values[0], WizardDirValue);
    if not Result then
      MsgBox(CustomMessage('UserDataInvalid'), mbInformation, MB_OK);
  end;
  if (CurPageID = ThirdPartyLicensePage.ID) and WizardIsComponentSelected('d3d12') and not ThirdPartyLicenseAccepted.Checked then
  begin
    MsgBox(CustomMessage('ThirdPartyLicenseRequired'), mbInformation, MB_OK);
    Result := False;
  end;
#ifdef HasClassic
  if (CurPageID = ClassicLicensePage.ID) and WizardIsComponentSelected('classic') and not ClassicLicenseAccepted.Checked then
  begin
    MsgBox(CustomMessage('ClassicLicenseRequired'), mbInformation, MB_OK);
    Result := False;
  end;
#endif
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + Space + CustomMessage('UserDataLabel') +
    ' ' + UserDataPage.Values[0] + NewLine + NewLine + MemoTypeInfo +
    NewLine + MemoComponentsInfo + NewLine + MemoGroupInfo + NewLine + MemoTasksInfo;
end;

procedure SaveUserDataLocation;
var
  Root, Marker, MigrationSource: String;
begin
  Root := NormalizeUserDataPath(UserDataPage.Values[0]);
  if not IsValidUserDataRoot(Root, WizardDirValue) or not ForceDirectories(Root) then
    RaiseException(CustomMessage('UserDataWriteFailed'));
  Marker := AddBackslash(Root) + UserDataMarkerName;
  { Never rewrite an existing marker: Initialized belongs to the App's migration
    transaction, and setup must not reset it during upgrades/reinstallation. }
  if not FileExists(Marker) then
    if not SaveStringToFile(Marker,
      '[MDA]'#13#10'AppId=' + UserDataAppId + #13#10'LayoutVersion=1'#13#10, False) then
      RaiseException(CustomMessage('UserDataWriteFailed'));
  if not HasUserDataMarker(Root) then
    RaiseException(CustomMessage('UserDataWriteFailed'));
  if not SameUserDataPath(Root, OriginalUserDataRoot) then
  begin
    MigrationSource := OriginalUserDataRoot;
    { Repeated installs before first launch keep the original migration source. }
    if HasUserDataMarker(OriginalUserDataRoot) and
      (GetIniString('MDA', 'Initialized', '', AddBackslash(OriginalUserDataRoot) + UserDataMarkerName) <> '1') and
      (OriginalPreviousUserDataRoot <> '') then
      MigrationSource := OriginalPreviousUserDataRoot;
    if not SameUserDataPath(Root, MigrationSource) then
      if not RegWriteStringValue(HKCU, UserDataRegistryKey, 'PreviousUserDataRoot', MigrationSource) then
        RaiseException(CustomMessage('UserDataWriteFailed'));
  end;
  if not RegWriteStringValue(HKCU, UserDataRegistryKey, 'UserDataRoot', Root) then
    RaiseException(CustomMessage('UserDataWriteFailed'));
end;

{ Reconcile only MDA's own values. Do not carry the old uninsdeletekey
  instructions forward: a different handler can take over after setup. }
function OpenCommand(Exe: String): String;
begin
  Result := '"' + Exe + '" --open "%1"';
end;

function IconValue(Exe: String): String;
begin
  Result := '"' + Exe + '",0';
end;

function EditorPathMatches(Exe: String): Boolean;
begin
  Result := (AllowCurrent and (CompareText(Exe, ExpandConstant('{app}\Mda.App.exe')) = 0)) or
    ((PreviousEntry <> '') and (CompareText(Exe, PreviousEntry) = 0));
end;

function ManagedCommand(Key: String; var Exe: String): Boolean;
var
  Command: String;
begin
  Result := False;
  if not RegQueryStringValue(HKCU, Key + OpenVerb, '', Command) then Exit;
  if Length(Command) <= Length(OpenCommand('')) then Exit;
  Exe := Copy(Command, 2, Length(Command) - Length(OpenCommand('')));
  Result := EditorPathMatches(Exe) and (CompareText(Command, OpenCommand(Exe)) = 0);
end;

procedure RemoveMatching(Key, Name, Expected: String);
var
  Value: String;
begin
  if RegQueryStringValue(HKCU, Key, Name, Value) and (CompareText(Value, Expected) = 0) then
  begin
    if not RegDeleteValue(HKCU, Key, Name) then
      RaiseException(CustomMessage('TransferFailed'));
    if Key <> RegisteredApps then RegDeleteKeyIfEmpty(HKCU, Key);
  end;
end;

procedure WriteSetupValue(Key, Name, Value: String);
begin
  if not RegWriteStringValue(HKCU, Key, Name, Value) then
    RaiseException(CustomMessage('TransferFailed'));
end;

function ManagedIcon(Value: String): Boolean;
var
  Exe: String;
begin
  Result := False;
  if Length(Value) <= Length(IconValue('')) then Exit;
  Exe := Copy(Value, 2, Length(Value) - Length(IconValue('')));
  Result := EditorPathMatches(Exe) and (CompareText(Value, IconValue(Exe)) = 0);
end;

function MatchesOrAbsent(Key, Name, Expected: String): Boolean;
var
  Value: String;
begin
  Result := not RegValueExists(HKCU, Key, Name) or
    (RegQueryStringValue(HKCU, Key, Name, Value) and (CompareText(Value, Expected) = 0));
end;

procedure RemoveOpenCommand(Key, Exe: String);
begin
  RemoveMatching(Key + OpenVerb, '', OpenCommand(Exe));
  RegDeleteKeyIfEmpty(HKCU, Key + '\shell\open');
  RegDeleteKeyIfEmpty(HKCU, Key + '\shell');
  RegDeleteKeyIfEmpty(HKCU, Key);
end;

procedure ReconcileType(Extension, ProgId, Description, Task: String; Mode: Integer);
var
  Key, Exe, AppKey, LegacyKey, DefaultKey, Candidates, Icon, Current: String;
  Owned, Selected: Boolean;
begin
  Key := Classes + ProgId;
  DefaultKey := Classes + Extension;
  Candidates := DefaultKey + '\OpenWithProgids';
  AppKey := Classes + 'Applications\Mda.App.exe';
  LegacyKey := Classes + 'Applications\' + LegacyEditor;
  Current := ExpandConstant('{app}\Mda.App.exe');
  Selected := False;
  if Mode <> RemoveShell then Selected := WizardIsTaskSelected(Task);
  Owned := ManagedCommand(Key, Exe);
  if Selected then
  begin
    if (RegKeyExists(HKCU, Key) and not Owned) or
      (RegValueExists(HKCU, Key + '\DefaultIcon', '') and
       (not RegQueryStringValue(HKCU, Key + '\DefaultIcon', '', Icon) or not ManagedIcon(Icon))) or
      not MatchesOrAbsent(Key, '', Description) or
      not MatchesOrAbsent(Candidates, ProgId, '') or
      not MatchesOrAbsent(Capabilities + '\FileAssociations', Extension, ProgId) or
      not MatchesOrAbsent(AppKey + '\SupportedTypes', Extension, '') then
      RaiseException(CustomMessage('TransferFailed'));
    if Mode = ApplyShell then
    begin
      WriteSetupValue(Key + OpenVerb, '', OpenCommand(Current));
      WriteSetupValue(Key, '', Description);
      WriteSetupValue(Key + '\DefaultIcon', '', IconValue(Current));
      WriteSetupValue(Candidates, ProgId, '');
      WriteSetupValue(Capabilities + '\FileAssociations', Extension, ProgId);
      WriteSetupValue(AppKey + '\SupportedTypes', Extension, '');
      if CanClaimUnassignedExtension(Extension) then WriteSetupValue(DefaultKey, '', ProgId);
    end;
  end
  else if Owned and (Mode <> CheckShell) then
  begin
    RemoveMatching(DefaultKey, '', ProgId);
    RemoveMatching(Candidates, ProgId, '');
    RemoveMatching(Capabilities + '\FileAssociations', Extension, ProgId);
    RemoveMatching(Key + '\DefaultIcon', '', IconValue(Exe));
    RemoveMatching(Key, '', Description);
    RemoveOpenCommand(Key, Exe);
  end;
  if Mode <> CheckShell then
  begin
    if not Selected and ManagedCommand(AppKey, Exe) then
      RemoveMatching(AppKey + '\SupportedTypes', Extension, '');
    if ManagedCommand(LegacyKey, Exe) then
      RemoveMatching(LegacyKey + '\SupportedTypes', Extension, '');
  end;
end;

procedure ReconcileShell(Mode: Integer);
var
  AppKey, LegacyKey, Exe, Current, Value: String;
  Selected, Owned, OwnsCapabilities: Boolean;
begin
  AppKey := Classes + 'Applications\Mda.App.exe';
  LegacyKey := Classes + 'Applications\' + LegacyEditor;
  Current := ExpandConstant('{app}\Mda.App.exe');
  Selected := False;
  if Mode <> RemoveShell then Selected := HasFileAssociationTasks;
  Owned := ManagedCommand(AppKey, Exe);
  OwnsCapabilities := RegQueryStringValue(HKCU, Capabilities, 'ApplicationIcon', Value) and
    ManagedIcon(Value) and (Owned or ManagedCommand(LegacyKey, Exe));
  if Selected and ((RegKeyExists(HKCU, AppKey) and not Owned) or
    (RegValueExists(HKCU, Capabilities, 'ApplicationIcon') and not OwnsCapabilities) or
    not MatchesOrAbsent(AppKey, 'FriendlyAppName', FriendlyName) or
    not MatchesOrAbsent(Capabilities, 'ApplicationName', UserDataAppId) or
    not MatchesOrAbsent(RegisteredApps, UserDataAppId, Capabilities)) then
    RaiseException(CustomMessage('TransferFailed'));

  if Selected and (Mode = ApplyShell) then
  begin
    WriteSetupValue(AppKey + OpenVerb, '', OpenCommand(Current));
    WriteSetupValue(Capabilities, 'ApplicationIcon', IconValue(Current));
  end;

  ReconcileType('.pma', 'MDA.AdvanceProject', 'MDA Advance project', 'associatepma', Mode);
  ReconcileType('.pmc', 'MDA.ClassicProject', 'MDA Classic project', 'associatepmc', Mode);
  ReconcileType('.pmm', 'MDA.MmdProject', 'MMD project', 'associatepmm', Mode);
  ReconcileType('.pmx', 'MDA.PmxModel', 'MMD PMX model', 'associatemodels', Mode);
  ReconcileType('.pmd', 'MDA.PmdModel', 'MMD PMD model', 'associatemodels', Mode);
  ReconcileType('.vmd', 'MDA.VmdMotion', 'MMD motion', 'associatemotions', Mode);
  ReconcileType('.vpd', 'MDA.VpdPose', 'MMD pose', 'associateposes', Mode);
  if Mode = CheckShell then Exit;
  if Selected then
  begin
    WriteSetupValue(AppKey, 'FriendlyAppName', FriendlyName);
    WriteSetupValue(RegisteredApps, UserDataAppId, Capabilities);
    WriteSetupValue(Capabilities, 'ApplicationName', UserDataAppId);
    if not RegValueExists(HKCU, Capabilities, 'ApplicationDescription') then
      WriteSetupValue(Capabilities, 'ApplicationDescription', CustomMessage('AssociationDescription'));
  end
  else
  begin
    if OwnsCapabilities then
    begin
      RemoveMatching(RegisteredApps, UserDataAppId, Capabilities);
      RemoveMatching(Capabilities, 'ApplicationName', UserDataAppId);
      RemoveMatching(Capabilities, 'ApplicationIcon', Value);
      RemoveMatching(Capabilities, 'ApplicationDescription', CustomMessage('AssociationDescription'));
    end;
    if ManagedCommand(AppKey, Exe) then
    begin
      RemoveMatching(AppKey, 'FriendlyAppName', FriendlyName);
      RemoveOpenCommand(AppKey, Exe);
    end;
  end;
  if ManagedCommand(LegacyKey, Exe) then
  begin
    RemoveMatching(LegacyKey, 'FriendlyAppName', FriendlyName);
    RemoveOpenCommand(LegacyKey, Exe);
  end;
end;

function OwnedLink(Path: String; RequireCurrent: Boolean): Boolean;
var
  Shell, Link: Variant;
  Target, WorkingDir, Arguments: String;
begin
  Result := False;
  if not HasNoUserDataReparsePoints(Path) or not FileExists(Path) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Link := Shell.CreateShortcut(Path);
    Target := Link.TargetPath;
    WorkingDir := Link.WorkingDirectory;
    Arguments := Link.Arguments;
    Result := EditorPathMatches(Target) and (Arguments = '') and
      (not RequireCurrent or (CompareText(Target, ExpandConstant('{app}\Mda.App.exe')) = 0)) and
      (CompareText(WorkingDir, ExtractFileDir(Target)) = 0);
  except
    Log('Unrecognized shortcut: ' + Path);
  end;
end;

function CanWriteLink(Path: String): Boolean;
begin
  Path := ExpandConstant(Path);
  Result := HasNoUserDataReparsePoints(Path) and not DirExists(Path) and
    (not FileExists(Path) or OwnedLink(Path, False));
end;

procedure RemoveLink(Path: String);
begin
  if OwnedLink(Path, False) and not DeleteFile(Path) then
    RaiseException(CustomMessage('TransferFailed'));
end;

function Transfer(Phase: String): Boolean;
var
  Params, Classic: String;
  Code: Integer;
  Lines: TArrayOfString;
begin
  Classic := 'no';
#ifdef HasClassic
  if WizardIsComponentSelected('classic') then Classic := 'yes';
#endif
  Params := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{tmp}\transfer.ps1') + '" -Phase ' + Phase +
    ' -Destination "' + NormalizeUserDataPath(WizardDirValue) + '" -ClassicSelection ' + Classic +
    ' -PackageVersion "{#MdaVersion}"';
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params,
    ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
  if not Result then
  begin
    Log('MDA transfer failed: ' + Phase + ' (' + IntToStr(Code) + ')');
    if LoadStringsFromFile(ExpandConstant('{tmp}\transfer-error.txt'), Lines) then
      if GetArrayLength(Lines) > 0 then Log(Lines[0]);
  end;
end;

procedure RestorePrevious;
begin
  if Prepared then
  begin
    if not Transfer('Rollback') then Log('Retained MDA transfer for retry');
    Prepared := False;
  end;
end;

procedure DeinitializeSetup;
begin
  RestorePrevious;
end;

function PrepareTransfer: String;
var
  Lines: TArrayOfString;
begin
  Result := CustomMessage('TransferFailed');
  if not IsPlainLocalUserDataPath(WizardDirValue) or
    not HasNoUserDataReparsePoints(WizardDirValue) or
    PathsOverlap(WizardDirValue, OriginalUserDataRoot) then Exit;
  if (OriginalPreviousUserDataRoot <> '') and
    PathsOverlap(WizardDirValue, OriginalPreviousUserDataRoot) then Exit;
  if not FileExists(ExpandConstant('{tmp}\transfer.ps1')) then
  begin
    ExtractTemporaryFile('components.ini');
    ExtractTemporaryFile('installer-components.ps1');
    ExtractTemporaryFile('transfer.ps1');
    ExtractTemporaryFile('mda-incoming.json');
  end;
  Prepared := True;
  try
    if not Transfer('Prepare') then Exit;
    if not LoadStringsFromFile(ExpandConstant('{tmp}\previous.txt'), Lines) then Exit;
    if GetArrayLength(Lines) <> 2 then Exit;
    if Copy(Lines[0], 1, 6) <> 'entry=' then Exit;
    PreviousEntry := Copy(Lines[0], 7, Length(Lines[0]));
    AllowCurrent := Lines[1] = 'resume=True';
    if (PreviousEntry <> '') and PathsOverlap(ExtractFileDir(PreviousEntry), UserDataPage.Values[0]) then Exit;
    if not CanWriteLink('{group}\MDA.lnk') or
      (WizardIsTaskSelected('desktopicon') and not CanWriteLink('{autodesktop}\MDA.lnk')) then Exit;
    ReconcileShell(CheckShell);
    Result := '';
  finally
    if Result <> '' then RestorePrevious;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { Inno has published its new uninstall record. A partial installation now
      needs a same-package retry, never an old/new mixture from rollback. }
    Prepared := False;
    AllowCurrent := True;
    if not Transfer('Verify') or not OwnedLink(ExpandConstant('{group}\MDA.lnk'), True) or
      (WizardIsTaskSelected('desktopicon') and not OwnedLink(ExpandConstant('{autodesktop}\MDA.lnk'), True)) then
      RaiseException(CustomMessage('TransferFailed'));
    ReconcileShell(ApplyShell);
    if WizardIsTaskSelected('desktopicon') then
      WriteSetupValue(UninstallKey, 'MdaDesktopTarget', ExpandConstant('{app}\Mda.App.exe'))
    else
    begin
      if PreviousEntry <> '' then RemoveLink(ExpandConstant('{autodesktop}\MDA.lnk'));
      if RegValueExists(HKCU, UninstallKey, 'MdaDesktopTarget') then
        RegDeleteValue(HKCU, UninstallKey, 'MdaDesktopTarget');
    end;
    SaveUserDataLocation;
    if not Transfer('Commit') then RaiseException(CustomMessage('TransferFailed'));
    TransferComplete := True;
  end;
end;

function MayLaunch: Boolean;
begin
  Result := TransferComplete;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if not TransferComplete then Result := 1;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if WizardIsComponentSelected('d3d12') then
  begin
    if WizardSilent then
    begin
      { Silent deployments must explicitly acknowledge the bundled third-party runtime terms. }
      if CompareText(ExpandConstant('{param:ACCEPTTHIRDPARTYLICENSES|no}'), 'yes') <> 0 then
        Result := CustomMessage('ThirdPartyLicenseRequired') + ' /ACCEPTTHIRDPARTYLICENSES=yes';
    end
    else if not ThirdPartyLicenseAccepted.Checked then
      Result := CustomMessage('ThirdPartyLicenseRequired');
  end;
#ifdef HasClassic
  if (Result = '') and WizardIsComponentSelected('classic') then
  begin
    if WizardSilent then
    begin
      { Silent deployments must explicitly acknowledge the same included license. }
      if CompareText(ExpandConstant('{param:ACCEPTCLASSICLICENSE|no}'), 'yes') <> 0 then
        Result := CustomMessage('ClassicLicenseRequired') + ' /ACCEPTCLASSICLICENSE=yes';
    end
    else if not ClassicLicenseAccepted.Checked then
      Result := CustomMessage('ClassicLicenseRequired');
  end;
#endif
  if (Result = '') and not IsValidUserDataRoot(UserDataPage.Values[0], WizardDirValue) then
    Result := CustomMessage('UserDataInvalid');
  { Refusing a runtime license must leave the previous installation intact. }
  if Result = '' then
  begin
    try
      Result := PrepareTransfer;
    except
      Log(GetExceptionMessage);
      Result := CustomMessage('TransferFailed');
    end;
  end;
end;

function InitializeUninstall: Boolean;
var
  Choice: Integer;
begin
  Result := True;
  DeletePersonalFiles := False;
  UninstallUserDataRoot := ExpandConstant('{localappdata}\MDA');
  RegQueryStringValue(HKCU, UserDataRegistryKey, 'UserDataRoot', UninstallUserDataRoot);
  if UninstallUserDataRoot = '' then
    UninstallUserDataRoot := ExpandConstant('{localappdata}\MDA');
  { A silent uninstall, including install-directory relocation, always keeps data.
    There is intentionally no command-line option that silently enables deletion. }
  if UninstallSilent or
    (CompareText(ExpandConstant('{param:KEEPUSERDATA|no}'), 'yes') = 0) then
    Exit;
  { Official TaskDialogMsgBox supports custom labels; the first/default button is
    keep, the second is explicit delete. Escape/Close cancels uninstall. }
  Choice := TaskDialogMsgBox(CustomMessage('UserDataUninstallTitle'),
    FmtMessage(CustomMessage('UserDataUninstallPrompt'), [UninstallUserDataRoot]),
    mbConfirmation, MB_YESNOCANCEL, [CustomMessage('UserDataKeep'), CustomMessage('UserDataDelete'),
     CustomMessage('UserDataCancel')], 0);
  Result := (Choice = IDYES) or (Choice = IDNO);
  DeletePersonalFiles := Choice = IDNO;
end;

function RemoveOwnedUserDataPath(Root, Target: String; Depth: Integer): Boolean;
var
  Entry: TFindRec;
  Attributes: LongWord;
  Prefix: String;
  ErrorCode: Integer;
begin
  Result := False;
  Prefix := AddBackslash(NormalizeUserDataPath(Root));
  Target := NormalizeUserDataPath(Target);
  { The root itself is never a recursive deletion target. Check every descended
    path again so that directory junctions and symbolic links are never followed. }
  if (Depth > 128) or
    (CompareText(Copy(Target, 1, Length(Prefix)), Prefix) <> 0) or
    not HasNoUserDataReparsePoints(Target) then
  begin
    Log('Keeping unsafe personal-data path: ' + Target);
    Exit;
  end;
  Attributes := UserDataGetFileAttributes(Target);
  if Attributes = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    Result := (ErrorCode = 2) or (ErrorCode = 3);
    Exit;
  end;
  if (Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then
    Exit;
  if (Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
  begin
    Result := DeleteFile(Target);
    Exit;
  end;
  Result := True;
  if FindFirst(AddBackslash(Target) + '*', Entry) then
  begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then
          if not RemoveOwnedUserDataPath(Root, AddBackslash(Target) + Entry.Name, Depth + 1) then
            Result := False;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
  if Result then
    Result := RemoveDir(Target);
end;

procedure RemovePersonalFiles;
var
  Root, CurrentLocator, Marker: String;
  Success: Boolean;
begin
  Root := UninstallUserDataRoot;
  Success := False;
  if IsPlainLocalUserDataPath(Root) then
    if HasNoUserDataReparsePoints(Root) and HasUserDataMarker(Root) and
      not PathsOverlap(Root, ExpandConstant('{app}')) then
    begin
      Root := NormalizeUserDataPath(Root);
      { Only this layout's owned categories and the exact legacy settings
        files are removed. Never traverse PreviousUserDataRoot or JSON history. }
      Success := RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Config', 0);
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Plugins-v3', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Plugins', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Recovery', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Cache', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'Logs', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'editor-preferences.json', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'editor-preview.json', 0) then
        Success := False;
      if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'editor-output.json', 0) then
        Success := False;
      { ProjectCache is an old app-owned cache, only at the old default location. }
      if SameUserDataPath(Root, ExpandConstant('{localappdata}\MDA')) then
        if not RemoveOwnedUserDataPath(Root, AddBackslash(Root) + 'ProjectCache', 0) then
          Success := False;
      if Success then
      begin
        Marker := AddBackslash(Root) + UserDataMarkerName;
        Success := HasUserDataMarker(Root) and DeleteFile(Marker);
        if Success and UserDataDirectoryEmpty(Root) then
          Success := RemoveDir(Root);
      end;
    end;
  if Success then
  begin
    { Preserve a locator changed by a newer install or another running session. }
    if RegQueryStringValue(HKCU, UserDataRegistryKey, 'UserDataRoot', CurrentLocator) then
      if SameUserDataPath(CurrentLocator, Root) then
      begin
        RegDeleteValue(HKCU, UserDataRegistryKey, 'UserDataRoot');
        RegDeleteValue(HKCU, UserDataRegistryKey, 'PreviousUserDataRoot');
      end;
  end
  else
  begin
    Log('Personal-data removal incomplete; keeping the location registry values: ' + Root);
    if not UninstallSilent then
      MsgBox(CustomMessage('UserDataDeleteFailed'), mbInformation, MB_OK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DesktopTarget: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    AllowCurrent := True;
    ReconcileShell(RemoveShell);
    RemoveLink(ExpandConstant('{group}\MDA.lnk'));
    if RegQueryStringValue(HKCU, UninstallKey, 'MdaDesktopTarget', DesktopTarget) and
      EditorPathMatches(DesktopTarget) then RemoveLink(ExpandConstant('{autodesktop}\MDA.lnk'));
  end;
  if (CurUninstallStep = usPostUninstall) and DeletePersonalFiles then
    RemovePersonalFiles;
end;
