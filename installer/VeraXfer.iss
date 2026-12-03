; VeraXfer setup: a per-user install (no admin rights needed), from the same files as the zip.
; Built by CI: ISCC /DAppVersion=x.y.z /DSource=<package folder> installer\VeraXfer.iss
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Source
  #define Source "..\pkg\VeraXfer"
#endif

[Setup]
AppId={{6C1F3B57-9E2A-4D3B-8E7C-5A0B9D4C2E61}
AppName=VeraXfer
AppVersion={#AppVersion}
AppVerName=VeraXfer {#AppVersion}
AppPublisher=Ahasanul Adeeb Khan
AppPublisherURL=https://github.com/adeeb111/VeraXfer
; Per user: installs under your own profile, so it works on PCs where you are not an administrator.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\VeraXfer
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
LicenseFile={#Source}\LICENSE.txt
OutputDir=..\out\setup
OutputBaseFilename=VeraXfer-Setup-{#AppVersion}-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\VeraXfer.exe
SetupIconFile=..\src\Veraxfer.App\assets\veraxfer.ico
UninstallDisplayName=VeraXfer
; Closes a running VeraXfer before replacing it (transfers pause with their checkpoint).
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userprograms}\VeraXfer"; Filename: "{app}\VeraXfer.exe"
Name: "{userdesktop}\VeraXfer"; Filename: "{app}\VeraXfer.exe"; Tasks: desktopicon

[Registry]
; The app writes these itself when you click Connect browser; the uninstaller removes them again.
; Your settings, history and saved passwords (in %LOCALAPPDATA%\VeraXfer) are left in place.
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\com.veraxfer.host"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\com.veraxfer.host"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Mozilla\NativeMessagingHosts\com.veraxfer.host"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Classes\veraxfer"; Flags: uninsdeletekey dontcreatekey

[Run]
Filename: "{app}\VeraXfer.exe"; Description: "Start VeraXfer"; Flags: nowait postinstall skipifsilent
