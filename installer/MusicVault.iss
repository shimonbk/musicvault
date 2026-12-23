#ifndef Payload
  #error Supply Payload, Destination and ReleaseVersion via package.ps1
#endif
[Setup]
AppId={{33A85A8A-402A-47D1-B082-DCD262C25522}
AppName=MusicVault
AppVersion={#ReleaseVersion}
AppPublisher=MusicVault
AppPublisherURL=https://github.com/shimonbk/musicvault
DefaultDirName={localappdata}\Programs\MusicVault
DefaultGroupName=MusicVault
PrivilegesRequired=lowest
DisableDirPage=no
DisableProgramGroupPage=yes
AllowNoIcons=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19045
AppMutex=MusicVault.33A85A8A.Running
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\MusicVault.exe
SetupIconFile=..\src\MusicVault.Desktop\MusicVault.ico
OutputDir={#Destination}
OutputBaseFilename=MusicVault-{#ReleaseVersion}-win-x64-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "MusicVault.install"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs; Excludes: "\Data\*"

[Icons]
Name: "{group}\MusicVault"; Filename: "{app}\MusicVault.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\MusicVault"; Filename: "{app}\MusicVault.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
function GetFileAttributesW(Name: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function GetDriveTypeW(Name: String): Integer;
  external 'GetDriveTypeW@kernel32.dll stdcall';

function HasLink(Path: String): Boolean;
var
  Item: TFindRec;
  Child: String;
begin
  Result := False;
  if FindFirst(Path + '\*', Item) then begin
    try
      repeat
        if (Item.Name <> '.') and (Item.Name <> '..') then begin
          Child := Path + '\' + Item.Name;
          if (Item.Attributes and $400) <> 0 then begin
            Result := True;
            exit;
          end;
          if ((Item.Attributes and $10) <> 0) and (CompareText(Item.Name, 'Data') <> 0) then begin
            if HasLink(Child) then begin
              Result := True;
              exit;
            end;
          end;
        end;
      until not FindNext(Item);
    finally
      FindClose(Item);
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target, P: String;
  Entry: TFindRec;
begin
  Target := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Result := 'Choose a dedicated local writable folder without links.';
  if (Length(Target) <= 3) or (Copy(Target, 2, 2) <> ':\') then exit;
  if not (GetDriveTypeW(Copy(Target, 1, 3)) in [2, 3]) then exit;
  P := Target;
  while Length(P) > 3 do begin
    if DirExists(P) and ((GetFileAttributesW(P) and $400) <> 0) then exit;
    P := ExtractFileDir(P);
  end;
  Result := 'Choose an empty folder or an existing MusicVault installation.';
  if DirExists(Target) and not FileExists(Target + '\MusicVault.install') then begin
    if FindFirst(Target + '\*', Entry) then begin
      try
        repeat
          if (Entry.Name <> '.') and (Entry.Name <> '..') and
             not ((CompareText(Entry.Name, 'Data') = 0) and DirExists(Target + '\Data\Logs') and
                  FileExists(Target + '\Data\musicvault.db')) then exit;
        until not FindNext(Entry);
      finally
        FindClose(Entry);
      end;
    end;
  end;
  Result := 'A linked file or directory was found. Choose a new local folder.';
  if DirExists(Target) and HasLink(Target) then exit;
  Result := '';
end;
