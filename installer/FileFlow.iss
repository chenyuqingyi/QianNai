; 千奈资源管理喵（FileFlow）安装包脚本
; 编译器：Inno Setup 6（本机已安装到 %LOCALAPPDATA%\Programs\Inno Setup 6）
; 用法：powershell -File installer\build-installer.ps1（默认先 publish 再编译）
; 产物：dist\千奈资源管理喵-Setup-<版本>.exe

#define MyAppName "千奈资源管理喵"
#define MyAppExeName "FileFlow.exe"
#define MyAppPublisher "FileFlow"
#define MyAppVersion GetVersionNumbersString(SourcePath + "\..\release\FileFlow.exe")

[Setup]
; AppId 固定不变，后续升级才能识别为同一程序
AppId={{17DD0B01-F98A-4C85-9BD3-E833C6FC842C}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}

; 当前用户安装，不弹 UAC；配置与缓存本来就写在 %AppData% / %LocalAppData%
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\FileFlow
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes

; 与 csproj 的 SupportedOSPlatformVersion / RuntimeIdentifier 对齐
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputDir=..\dist
OutputBaseFilename=千奈资源管理喵-Setup-{#MyAppVersion}
SetupIconFile=..\FileFlow\assets\fileflow.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

; 覆盖安装前自动关闭正在运行的旧版本
CloseApplications=yes
RestartApplications=no

Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern

[Languages]
Name: "chs"; MessagesFile: "lang\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标："
Name: "contextmenu"; Description: "把「移动到文件夹…/复制到文件夹…」加入资源管理器右键菜单"; GroupDescription: "系统集成："

[Files]
; 跳过调试符号、崩溃转储工具与 XML 文档，减小安装包体积
Source: "..\release\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,createdump.exe,*.xml"
; 公钥证书随安装包分发，安装时写入当前用户证书存储
Source: "signing\chenyuqingyi-CodeSigning.cer"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; 与 FileFlow.exe --install-context-menu 写入的内容保持一致（HKCU，无需管理员）
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.MoveTo"; ValueType: string; ValueName: ""; ValueData: "移动到文件夹…"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.MoveTo"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.MoveTo"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.MoveTo\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --move-to ""%*"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.CopyTo"; ValueType: string; ValueName: ""; ValueData: "复制到文件夹…"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.CopyTo"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.CopyTo"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\FileFlow.CopyTo\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --copy-to ""%*"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.MoveTo"; ValueType: string; ValueName: ""; ValueData: "移动到文件夹…"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.MoveTo"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.MoveTo"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.MoveTo\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --move-to ""%1"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.CopyTo"; ValueType: string; ValueName: ""; ValueData: "复制到文件夹…"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.CopyTo"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.CopyTo"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\FileFlow.CopyTo\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --copy-to ""%1"""; Tasks: contextmenu

[Run]
; 自动把自签名证书装入当前用户的根证书与发布者信任存储，使已安装程序的签名显示为有效
Filename: "{sys}\certutil.exe"; Parameters: "-user -addstore -f Root ""{tmp}\chenyuqingyi-CodeSigning.cer"""; Flags: runhidden waituntilterminated; StatusMsg: "正在安装签名证书（根证书）..."
Filename: "{sys}\certutil.exe"; Parameters: "-user -addstore -f TrustedPeople ""{tmp}\chenyuqingyi-CodeSigning.cer"""; Flags: runhidden waituntilterminated; StatusMsg: "正在安装签名证书（受信任人）..."
Filename: "{sys}\certutil.exe"; Parameters: "-user -addstore -f TrustedPublisher ""{tmp}\chenyuqingyi-CodeSigning.cer"""; Flags: runhidden waituntilterminated; StatusMsg: "正在安装签名证书（受信任的发布者）..."
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
{ 卸载时确保清理右键菜单：覆盖「安装时未勾选、之后在应用设置里手动开启」的情况 }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shell\FileFlow.MoveTo');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shell\FileFlow.CopyTo');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shell\FileFlow.MoveTo');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shell\FileFlow.CopyTo');
  end;
end;
