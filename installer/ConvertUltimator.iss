; Convert Ultimator installer for Inno Setup 6.7
;
; Built by build.ps1, which passes:
;   /DAppVersion=1.2.3            version shown to the user
;   /DAppVersionNumeric=1.2.3     numeric version for the file version resource
;   /DPublishDir=<abs path>       output of "dotnet publish -r win-x64", with FFmpeg in ffmpeg\
;
; Manual build from the repository root after publishing:
;   ISCC.exe /DAppVersion=1.0.0 installer\ConvertUltimator.iss

#if VER < EncodeVer(6,3,0)
  #error Inno Setup 6.3 or newer is required.
#endif

#define AppName "Convert Ultimator"
#define AppExeName "ConvertUltimator.exe"
#define AppPublisher "afzalwasfi"
#define AppUrl "https://github.com/afzalwasfi/convert-ultimator"

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppVersionNumeric
  #define AppVersionNumeric AppVersion
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

[Setup]
; Never change AppId: Windows uses it to find an existing install for upgrades and uninstall.
AppId={{9943CB6E-9A5B-4246-ACAF-AAA95DEF5B3D}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
AppCopyright=Copyright (c) 2026 {#AppPublisher}

; Installs for the current user without administrator rights, in %LOCALAPPDATA%\Programs.
; The dialog still offers an install for all users in Program Files. An upgrade reuses the
; mode of the existing install without asking (UsePreviousPrivileges, on by default).
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
SetupMutex=ConvertUltimatorSetup,Global\ConvertUltimatorSetup
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

WizardStyle=modern
SetupIconFile=..\assets\icon.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
LicenseFile=..\LICENSE

Compression=lzma2/ultra64
SolidCompression=yes
; ffmpeg.exe and ffprobe.exe are 110 MB each and nearly the same inside. The dictionary has to reach
; from one to the other, which makes the setup 25 MB smaller. Compressing with it needs a 64-bit process.
LZMADictionarySize=131072
LZMAUseSeparateProcess=yes
OutputDir=..\dist
OutputBaseFilename=ConvertUltimator-Setup-{#AppVersion}-win-x64

; Setup uses the Restart Manager to find a running copy and offers to close it.
; The uninstaller has no such option, so [Code] checks for it below.
CloseApplications=yes
RestartApplications=no

VersionInfoVersion={#AppVersionNumeric}
VersionInfoProductVersion={#AppVersionNumeric}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup
VersionInfoCopyright=Copyright (c) 2026 {#AppPublisher}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec

[Code]
// A running exe can't be opened for writing, so this also finds a copy running as administrator.
function IsAppRunning(): Boolean;
var
  ExePath: String;
  Stream: TFileStream;
begin
  Result := False;
  ExePath := ExpandConstant('{app}\{#AppExeName}');
  if not FileExists(ExePath) then
    Exit;
  try
    Stream := TFileStream.Create(ExePath, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

// The uninstaller can't close the app itself and would leave a running exe behind.
function InitializeUninstall(): Boolean;
begin
  Result := True;
  while IsAppRunning() do
  begin
    if SuppressibleMsgBox('{#AppName} is running. Close it, then choose Retry.', mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
  end;
end;
