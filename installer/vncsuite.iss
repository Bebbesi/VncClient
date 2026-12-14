; Windows installer. Build with installer\build.ps1, which publishes the program first.

#define AppName "VNC"
#define AppExe "VncSuite.exe"
#define RunningMutex "VncSuite.Running"
#ifndef Version
  #error Pass /DVersion=x.y.z, or run build.ps1
#endif

[Setup]
AppId={{7B0E4D2A-5C1F-4E8B-9A36-2F6D8C41B7E5}
AppName={#AppName}
AppVersion={#Version}
AppVerName={#AppName} {#Version}
VersionInfoVersion={#Version}

; Per user by default, so no administrator prompt. Pass /ALLUSERS for Program Files.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
DefaultDirName={autopf}\VncSuite
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Setup and uninstall ask for a running copy (sharing included) to be closed first.
AppMutex={#RunningMutex}

OutputDir=out
OutputBaseFilename=VNC-Setup-{#Version}
Compression=lzma2/max
SolidCompression=yes

; The same black, gray and white as the program.
WizardStyle=modern dark hidebevels includetitlebar
WizardBackColor=#141414
WizardImageFile=
WizardSmallImageFile=stage-icon.png
SetupIconFile=..\src\Vnc.App\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "stage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; Settings in %APPDATA%\VncSuite are the user's and stay after uninstalling.

[Code]
// The stock pictures beside the folder boxes are the only colour in the wizard.
procedure InitializeWizard();
begin
  WizardForm.SelectDirBitmapImage.Visible := False;
  WizardForm.SelectDirLabel.Left := WizardForm.SelectDirBitmapImage.Left;
  WizardForm.SelectDirLabel.Width := WizardForm.SelectDirBrowseLabel.Width;
end;
