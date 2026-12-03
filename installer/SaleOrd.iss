; ============================================================
;  SaleOrd Setup — Inno Setup 6 Script
;
;  Build steps:
;   1. Publish the web app (framework-dependent — the ASP.NET Core Hosting
;      Bundle, installed as a prerequisite below, provides the runtime):
;        dotnet publish ..\SaleOrd.csproj -c Release -o payload\WebApp
;   2. Publish the Setup wizard (self-contained, so it needs no prerequisite
;      of its own):
;        dotnet publish ..\SaleOrd.Setup\SaleOrd.Setup.csproj -c Release ^
;          -r win-x64 --self-contained true -p:PublishSingleFile=true ^
;          -o payload\Setup
;   3. Compile this script: ISCC.exe SaleOrd.iss
;   4. Output: Output\SaleOrdSetup.exe
;
;  This installs the full SaleOrd web app under IIS: copies the published
;  site + the Setup wizard, downloads/installs the ASP.NET Core Hosting
;  Bundle if missing, then launches SaleOrd.Setup.exe to detect/install SQL
;  Server, create+migrate the database, create the IIS site/app pool, and
;  write the connection string into the deployed appsettings.json. Modeled
;  on SyncMast's installer (SyncMast.iss) — same prerequisite-download and
;  uninstall-cleanup pattern, scoped to SaleOrd's own registry key/site
;  names. The web app's own license activation happens in-app after
;  install (Settings, once logged in as the seeded admin) — this installer
;  does not handle licensing.
; ============================================================

#define MyAppName      "SaleOrd"
#define MyAppVersion   "1.0.0"
#define MyAppPublisher "SaleOrd"

; --- Prerequisite download URL (VERIFY / update to current 8.0.x before release) ---
#define HostingBundleUrl  "https://aka.ms/dotnet/8.0/dotnet-hosting-win.exe"

[Setup]
AppId={{7AC872DA-E971-40B0-923D-E7BC4694E342}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
DefaultDirName={autopf}\SaleOrd
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=Output
OutputBaseFilename=SaleOrdSetup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
SetupIconFile=..\wwwroot\favicon.ico
UninstallDisplayName={#MyAppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

; ============================================================
;  Files to install
; ============================================================
[Files]
Source: "payload\WebApp\*"; DestDir: "{app}\WebApp"; Flags: recursesubdirs createallsubdirs ignoreversion
; Excludes strips a handful of files MSBuild copies into SaleOrd.Setup's own
; publish output purely as a side effect of its ProjectReference to
; SaleOrd.csproj (the referenced web project's own .pdb/runtimeconfig.json,
; its Content-copy appsettings*.json, and the ASP.NET Core in-process
; hosting native module) — harmless clutter SaleOrd.Setup.exe never reads
; (it only ever touches {app}\WebApp\appsettings.json, a different path),
; but no reason to ship it.
Source: "payload\Setup\*";  DestDir: "{app}\Setup";  \
    Excludes: "SaleOrd.pdb,SaleOrd.runtimeconfig.json,appsettings.json,appsettings.Development.json,aspnetcorev2_inprocess.dll"; \
    Flags: recursesubdirs createallsubdirs ignoreversion

; ============================================================
;  Launch the Setup wizard right after files are copied — it detects/
;  installs SQL Server, creates+migrates the database, configures IIS, and
;  writes appsettings.json. Blocking (waituntilterminated) because nothing
;  about the install is actually done until the wizard finishes.
; ============================================================
[Run]
Filename: "{app}\Setup\SaleOrd.Setup.exe"; Parameters: "/DIR=""{app}"""; \
    StatusMsg: "Configuring SaleOrd (SQL, database, IIS)..."; Flags: runascurrentuser waituntilterminated

; ============================================================
;  Uninstall cleanup — reads back the IIS site/pool this install actually
;  created (may differ from the defaults if the admin changed them in the
;  wizard) and removes them; the SQL database is intentionally left intact.
; ============================================================
[Code]
var
  DownloadPage: TDownloadWizardPage;

// True if a runtime of the given major version (e.g. "8.") is present in the
// shared framework folder — version-specific, not just "any runtime".
function HasRuntime(SharedFolder, MajorPrefix: String): Boolean;
var
  FindRec: TFindRec;
  BasePath: String;
begin
  Result := False;
  BasePath := ExpandConstant('{commonpf}\dotnet\shared\' + SharedFolder);
  if FindFirst(BasePath + '\' + MajorPrefix + '*', FindRec) then
  try
    repeat
      if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
      begin
        Result := True;
        Break;
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

function AspNetCoreInstalled: Boolean;
begin
  Result := HasRuntime('Microsoft.AspNetCore.App', '8.');
end;

// Reads the IIS site/pool the wizard actually created (falls back to defaults).
function RegOrDefault(ValueName, Default: String): String;
begin
  if not RegQueryStringValue(HKLM, 'SOFTWARE\SaleOrd', ValueName, Result) then
    Result := Default;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  appcmd, site, pool: String;
  rc: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    appcmd := ExpandConstant('{sys}\inetsrv\appcmd.exe');
    if FileExists(appcmd) then
    begin
      site := RegOrDefault('IisSiteName', 'SaleOrd');
      pool := RegOrDefault('IisAppPool',  'SaleOrd');
      Exec(appcmd, 'delete site "'    + site + '"', '', SW_HIDE, ewWaitUntilTerminated, rc);
      Exec(appcmd, 'delete apppool "' + pool + '"', '', SW_HIDE, ewWaitUntilTerminated, rc);
    end;
    RegDeleteKeyIncludingSubkeys(HKLM, 'SOFTWARE\SaleOrd');
    // Note: the SQL database is intentionally left intact on uninstall.
  end;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing),
    'Downloading required runtime...', nil);
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True; // continue
end;

// Queue + download the Hosting Bundle before files are copied, if missing.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  TmpHosting: String;
  ResultCode: Integer;
begin
  Result := '';
  if AspNetCoreInstalled then exit;

  DownloadPage.Clear;
  DownloadPage.Add('{#HostingBundleUrl}', 'dotnet-hosting-bundle.exe', '');

  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
    except
      Result := 'Failed to download prerequisites: ' + GetExceptionMessage;
      exit;
    end;
  finally
    DownloadPage.Hide;
  end;

  TmpHosting := ExpandConstant('{tmp}\dotnet-hosting-bundle.exe');
  if FileExists(TmpHosting) then
  begin
    if not Exec(TmpHosting, '/install /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, ResultCode) then
      Result := 'Failed to launch ASP.NET Core Hosting Bundle installer.'
    else if (ResultCode <> 0) and (ResultCode <> 3010) then
      Result := 'Hosting Bundle install failed (code ' + IntToStr(ResultCode) + ').';
    if ResultCode = 3010 then NeedsRestart := True;
  end;
end;
