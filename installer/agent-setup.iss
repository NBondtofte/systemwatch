[Setup]
AppName=SystemWatch Agent
AppVersion=1.0.10
AppPublisher=SystemWatch
DefaultDirName={autopf}\SystemWatch Agent
DefaultGroupName=SystemWatch Agent
UninstallDisplayIcon={app}\SystemWatch.Agent.exe
OutputDir=..\publish\installer
OutputBaseFilename=SystemWatchAgent-Setup-1.0.10
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\publish\agent-win-x64\SystemWatch.Agent.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\agent-win-x64\SystemWatch.Agent.pdb"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\agent-win-x64\appsettings.json"; DestDir: "{app}"; Flags: ignoreversion onlyifdoesntexist

[Code]
var
  ServerPage: TInputQueryWizardPage;

function GetExistingServerUrl(): String;
var
  ConfigFile: String;
  Lines: TArrayOfString;
  I, P1, P2: Integer;
  Line: String;
begin
  Result := '';
  ConfigFile := ExpandConstant('{autopf}\SystemWatch Agent\appsettings.json');
  if FileExists(ConfigFile) then
  begin
    if LoadStringsFromFile(ConfigFile, Lines) then
    begin
      for I := 0 to GetArrayLength(Lines) - 1 do
      begin
        Line := Trim(Lines[I]);
        if Pos('"ServerUrl"', Line) > 0 then
        begin
          // Extract URL from: "ServerUrl": "http://1.2.3.4:5000"
          // Find the value between the second and third double-quotes after ServerUrl
          P1 := Pos('http', Line);
          if P1 > 0 then
          begin
            P2 := Length(Line);
            // Trim trailing comma, quotes, whitespace
            while (P2 > P1) and ((Line[P2] = '"') or (Line[P2] = ',') or (Line[P2] = ' ')) do
              P2 := P2 - 1;
            Result := Copy(Line, P1, P2 - P1 + 1);
          end;
          Break;
        end;
      end;
    end;
  end;
end;

procedure ParseHostPort(Url: String; var Host: String; var Port: String);
var
  Rest: String;
  LastColon: Integer;
  I: Integer;
begin
  Host := 'localhost';
  Port := '5000';
  Rest := Url;
  // Strip any protocol prefix (http://, https://, http//, etc.)
  StringChangeEx(Rest, 'https://', '', True);
  StringChangeEx(Rest, 'http://', '', True);
  StringChangeEx(Rest, 'http//', '', True);
  // Strip any trailing slash
  if (Length(Rest) > 0) and (Rest[Length(Rest)] = '/') then
    Rest := Copy(Rest, 1, Length(Rest) - 1);
  // Find last colon for port
  LastColon := 0;
  for I := 1 to Length(Rest) do
  begin
    if Rest[I] = ':' then
      LastColon := I;
  end;
  if LastColon > 0 then
  begin
    Host := Copy(Rest, 1, LastColon - 1);
    Port := Copy(Rest, LastColon + 1, Length(Rest));
  end else
    Host := Rest;
end;

procedure InitializeWizard;
var
  PrevUrl: String;
  PrevHost: String;
  PrevPort: String;
begin
  ServerPage := CreateInputQueryPage(wpSelectDir,
    'Server Configuration',
    'Enter the SystemWatch server address',
    'Enter the IP address or hostname of the SystemWatch desktop application.' + #13#10 +
    'The agent will connect to this server to report system information.');
  ServerPage.Add('Server address (e.g. 192.168.1.100):', False);
  ServerPage.Add('Server port:', False);

  PrevUrl := GetExistingServerUrl();
  if PrevUrl <> '' then
  begin
    ParseHostPort(PrevUrl, PrevHost, PrevPort);
    ServerPage.Values[0] := PrevHost;
    ServerPage.Values[1] := PrevPort;
  end else
  begin
    ServerPage.Values[0] := 'localhost';
    ServerPage.Values[1] := '5000';
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = ServerPage.ID then
  begin
    if ServerPage.Values[0] = '' then
    begin
      MsgBox('Please enter a server address.', mbError, MB_OK);
      Result := False;
    end;
    if ServerPage.Values[1] = '' then
    begin
      MsgBox('Please enter a server port.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

procedure WriteAppSettings;
var
  ConfigFile: String;
  ServerUrl: String;
begin
  ConfigFile := ExpandConstant('{app}\appsettings.json');
  ServerUrl := 'http://' + ServerPage.Values[0] + ':' + ServerPage.Values[1];

  SaveStringToFile(ConfigFile,
    '{' + #13#10 +
    '  "Logging": {' + #13#10 +
    '    "LogLevel": {' + #13#10 +
    '      "Default": "Information",' + #13#10 +
    '      "Microsoft.Hosting.Lifetime": "Information"' + #13#10 +
    '    }' + #13#10 +
    '  },' + #13#10 +
    '  "ServerUrl": "' + ServerUrl + '",' + #13#10 +
    '  "ReportIntervalMinutes": "30",' + #13#10 +
    '  "HeartbeatIntervalSeconds": "60"' + #13#10 +
    '}' + #13#10, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    WriteAppSettings;

    // Stop existing service if running
    Exec('sc.exe', 'stop "SystemWatch Agent"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Delete existing service if exists
    Exec('sc.exe', 'delete "SystemWatch Agent"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Create and start Windows Service
    Exec('sc.exe', ExpandConstant('create "SystemWatch Agent" binPath= "{app}\SystemWatch.Agent.exe" start= auto DisplayName= "SystemWatch Agent"'), '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode);

    Exec('sc.exe', ExpandConstant('description "SystemWatch Agent" "SystemWatch monitoring agent - reports system information to the central server"'), '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode);

    Exec('sc.exe', 'start "SystemWatch Agent"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Set recovery options: restart on crash after 10s, 30s, 60s
    Exec('sc.exe', 'failure "SystemWatch Agent" reset= 86400 actions= restart/10000/restart/30000/restart/60000', '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec('sc.exe', 'stop "SystemWatch Agent"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('sc.exe', 'delete "SystemWatch Agent"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
