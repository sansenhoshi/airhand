; Airhand Windows WinUI 3 Installer (NSIS 3.x, x64, Mandatory Administrator)
; Self-extracting setup: registers Windows Service (SYSTEM), airhand:// protocol,
; firewall rules, autostart, shortcuts, optional VDD/usbip-win2 drivers, and uninstaller.

Unicode true
ManifestDPIAware true
ManifestDPIAwareness PerMonitorV2
RequestExecutionLevel admin
SetCompressor /SOLID lzma

!ifndef VERSION
  !define VERSION "0.4.4"
!endif
!ifndef VERSIONWITHBUILD
  !define VERSIONWITHBUILD "0.4.4.0"
!endif
!ifndef PAYLOAD_DIR
  !error "PAYLOAD_DIR must be defined via makensis /DPAYLOAD_DIR=..."
!endif
!ifndef OUTFILE
  !error "OUTFILE must be defined via makensis /DOUTFILE=..."
!endif
!ifndef REPO_ROOT
  !error "REPO_ROOT must be defined via makensis /DREPO_ROOT=..."
!endif
!ifndef ESTIMATEDSIZE
  !define ESTIMATEDSIZE "92000"
!endif

!define PRODUCTNAME "Airhand"
!define MANUFACTURER "Airhand"
!define BUNDLEID "app.airhand.client"
!define MAINBINARY "Airhand.WinUI.exe"
!define LAUNCHERBINARY "AirhandLauncher.exe"
!define LEGACYBINARY "airhand.exe"
!define APPDIR "$INSTDIR\app"
!define WEBVIEW2APPGUID "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Airhand"
!define MANUKEY "Software\airhand"
!define MANUPRODUCTKEY "Software\airhand\Airhand"
!define AIRHAND_RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define AIRHAND_USERKEY "Software\Airhand"
!define AIRHAND_STARTUPKEY "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
!define AIRHAND_VDDKEY "Software\Airhand\VirtualDisplay"
!define AIRHAND_PROTOCOLKEY "Software\Classes\airhand"
!define AIRHAND_USBIP_UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\{199505b0-b93d-4521-a8c7-897818e0205a}_is1"
!define FIXED_INSTALL_DIR "C:\Program Files\${PRODUCTNAME}"

!ifdef ADDITIONALPLUGINSPATH
  !addplugindir "${ADDITIONALPLUGINSPATH}"
!endif

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "nsDialogs.nsh"
!include "WordFunc.nsh"

!if /FileExists "${REPO_ROOT}\client\src-tauri\windows\usbip\usbip-win2-setup.exe"
  !if /FileExists "${REPO_ROOT}\client\src-tauri\windows\usbip\usbip-win2.nsh"
    !include "${REPO_ROOT}\client\src-tauri\windows\usbip\usbip-win2.nsh"
    !define AIRHAND_USBIP_SETUP "${REPO_ROOT}\client\src-tauri\windows\usbip\usbip-win2-setup.exe"
  !endif
!endif

Name "${PRODUCTNAME} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "${FIXED_INSTALL_DIR}"

VIProductVersion "${VERSIONWITHBUILD}"
VIAddVersionKey "ProductName" "${PRODUCTNAME}"
VIAddVersionKey "CompanyName" "${MANUFACTURER}"
VIAddVersionKey "FileDescription" "${PRODUCTNAME} Windows Setup (x64)"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "MIT License"

!define MUI_ICON "${PAYLOAD_DIR}\app\Airhand.ico"
!define MUI_UNICON "${PAYLOAD_DIR}\app\Airhand.ico"
!define MUI_ABORTWARNING

Var PassiveMode
Var UpdateMode
Var NoShortcutMode
Var AirhandRelaunch
Var AirhandExisting
Var AirhandRemoveVdd
Var AirhandVddCheckbox
Var DeleteUserPrefsCheckbox
Var DeleteUserPrefsState
Var ConfigUpgradeBackup
Var ConfigUpgradeSource
Var PreviousInstallDir

!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_WELCOME

!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_LICENSE "${PAYLOAD_DIR}\docs\LICENSE.txt"

!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_NOAUTOCLOSE
!define MUI_FINISHPAGE_SHOWREADME
!define MUI_FINISHPAGE_SHOWREADME_TEXT "$(CreateDesktopText)"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION CreateDesktopShortcut
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "$(LaunchAppText)"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchConsoleAsUser
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_FINISH

; Uninstaller pages
UninstPage custom un.AirhandVddPage un.AirhandVddPageLeave
UninstPage custom un.AirhandConfirmPage un.AirhandConfirmPageLeave
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

; ───────────────────────────── Localized Strings ─────────────────────────────

LangString MustBeAdmin ${LANG_SIMPCHINESE} "安装 ${PRODUCTNAME} 必须具有管理员权限！$\r$\n$\r$\n请右键点击安装程序，选择“以管理员身份运行”后重试。"
LangString MustBeAdmin ${LANG_ENGLISH} "Administrator privileges are required to install ${PRODUCTNAME}!$\r$\n$\r$\nPlease right-click the installer and choose 'Run as administrator'."

LangString MustBeAdminUninstall ${LANG_SIMPCHINESE} "卸载 ${PRODUCTNAME} 必须具有管理员权限！$\r$\n$\r$\n请以管理员身份运行卸载程序。"
LangString MustBeAdminUninstall ${LANG_ENGLISH} "Administrator privileges are required to uninstall ${PRODUCTNAME}!$\r$\n$\r$\nPlease run the uninstaller as administrator."

LangString MustBeWin10X64 ${LANG_SIMPCHINESE} "${PRODUCTNAME} 仅支持 64 位 Windows 10（1809 及以上）或 Windows 11 系统。"
LangString MustBeWin10X64 ${LANG_ENGLISH} "${PRODUCTNAME} requires 64-bit Windows 10 (1809 or later) or Windows 11."

LangString FixedInstallDirConfirm ${LANG_SIMPCHINESE} "${PRODUCTNAME} 需要安装到系统盘的 Program Files 目录：$\r$\nC:\Program Files\Airhand$\r$\n$\r$\n是否同意并继续安装？选择“否”将取消安装。"
LangString FixedInstallDirConfirm ${LANG_ENGLISH} "${PRODUCTNAME} must be installed in the system drive's Program Files folder:$\r$\nC:\Program Files\Airhand$\r$\n$\r$\nDo you agree and want to continue? Choosing No will cancel setup."

LangString CreateDesktopText ${LANG_SIMPCHINESE} "创建桌面快捷方式"
LangString CreateDesktopText ${LANG_ENGLISH} "Create desktop shortcut"

LangString LaunchAppText ${LANG_SIMPCHINESE} "打开 Airhand 控制台"
LangString LaunchAppText ${LANG_ENGLISH} "Open Airhand Console"

LangString WebView2Failed ${LANG_SIMPCHINESE} "未能自动安装 WebView2 运行时（远程终端功能需要此组件，桌面远控不受影响）。"
LangString WebView2Failed ${LANG_ENGLISH} "Could not install WebView2 Runtime automatically (required only for Remote Terminal; remote desktop still works)."

LangString ServiceInstallFailed ${LANG_SIMPCHINESE} "注册或启动 Airhand 系统服务失败（退出码：$0），本机被控服务可能无法正常工作。"
LangString ServiceInstallFailed ${LANG_ENGLISH} "Failed to register or start the Airhand system service (exit code: $0)."

LangString StillRunningAbort ${LANG_SIMPCHINESE} "检测到 Airhand 进程仍在占用安装目录中的文件，无法覆盖。请先在系统托盘退出 Airhand 后重试。"
LangString StillRunningAbort ${LANG_ENGLISH} "Airhand files are still in use and could not be closed automatically. Please exit Airhand from the system tray and retry."

LangString AskVdd ${LANG_SIMPCHINESE} "是否同时安装虚拟显示器驱动（推荐）？$\r$\n$\r$\n安装后支持：$\r$\n• 显示器关闭电源或无物理显示器（无头主机）时远程控制；$\r$\n• 远程防窥模式（本机物理屏幕黑屏、键鼠锁定，仅控制端可见可操作）。$\r$\n$\r$\n驱动平时处于停用状态，不占用显示桌面。若弹出设备软件确认，请选择“安装”。"
LangString AskVdd ${LANG_ENGLISH} "Install the Virtual Display Driver (recommended)?$\r$\n$\r$\nEnables:$\r$\n• Remote control when monitors are powered off or headless;$\r$\n• Privacy mode (blanks local screens and blocks local input while controlled).$\r$\n$\r$\nThe driver stays disabled when not in use. If Windows prompts to trust the driver software, choose Install."

LangString VddFailed ${LANG_SIMPCHINESE} "未能安装虚拟显示器驱动：无显示器远控和防窥模式暂不可用。稍后可以管理员身份运行 app\Airhand.WinUI.exe --install-vdd 重试。"
LangString VddFailed ${LANG_ENGLISH} "Could not install the Virtual Display Driver. You can retry later as administrator via: app\Airhand.WinUI.exe --install-vdd"

LangString VddForeign ${LANG_SIMPCHINESE} "检测到系统中已有其他程序（如 Sunshine）安装的 Virtual Display Driver，Airhand 未改动现有驱动。"
LangString VddForeign ${LANG_ENGLISH} "Another Virtual Display Driver (e.g. Sunshine) is already installed; Airhand left it untouched."

LangString AskUsbip ${LANG_SIMPCHINESE} "是否同时安装虚拟手柄驱动 usbip-win2？$\r$\n$\r$\n安装后，控制端连接的手柄可映射为本机 Xbox 360 手柄并支持游戏震动。安装期间本机 USB 键鼠可能短暂重连 1–2 秒。"
LangString AskUsbip ${LANG_ENGLISH} "Install the virtual gamepad driver (usbip-win2)?$\r$\n$\r$\nAllows remote controller gamepads to plug into this PC as Xbox 360 controllers with vibration. Local USB devices may briefly reconnect during setup."

LangString UsbipFailed ${LANG_SIMPCHINESE} "未能安装 usbip-win2（$0），远端手柄映射暂不可用；其余远控功能不受影响。"
LangString UsbipFailed ${LANG_ENGLISH} "Could not install usbip-win2 ($0). Remote gamepad forwarding will be unavailable."

LangString VddUninstTitle ${LANG_SIMPCHINESE} "虚拟显示器驱动"
LangString VddUninstTitle ${LANG_ENGLISH} "Virtual Display Driver"
LangString VddUninstSub ${LANG_SIMPCHINESE} "选择是否一并移除虚拟显示器驱动"
LangString VddUninstSub ${LANG_ENGLISH} "Choose whether to remove the driver as well"
LangString VddUninstBody ${LANG_SIMPCHINESE} "此电脑装有随 Airhand 安装的虚拟显示器驱动（用于关屏远控与防窥模式）。它平时停用不显示画面；保留它可在下次重装 Airhand 时免驱使用。"
LangString VddUninstBody ${LANG_ENGLISH} "The Virtual Display Driver installed with Airhand is present on this PC. Keeping it avoids reinstalling the driver if you install Airhand again later."
LangString VddUninstCheck ${LANG_SIMPCHINESE} "同时卸载虚拟显示器驱动"
LangString VddUninstCheck ${LANG_ENGLISH} "Also remove the Virtual Display Driver"

LangString UninstConfirmTitle ${LANG_SIMPCHINESE} "卸载 ${PRODUCTNAME}"
LangString UninstConfirmTitle ${LANG_ENGLISH} "Uninstall ${PRODUCTNAME}"
LangString UninstConfirmSub ${LANG_SIMPCHINESE} "从电脑中移除 ${PRODUCTNAME} 及其系统服务"
LangString UninstConfirmSub ${LANG_ENGLISH} "Remove ${PRODUCTNAME} and its Windows service from this computer"
LangString UninstConfirmBody ${LANG_SIMPCHINESE} "即将停止并注销 Airhand 系统服务、移除防火墙与协议注册，并删除程序文件。安装目录中的说明文档会保留：$\r$\n$INSTDIR"
LangString UninstConfirmBody ${LANG_ENGLISH} "Setup will stop and remove the Airhand system service and its program files. Documentation in the installation folder will be kept:$\r$\n$INSTDIR"
LangString UninstDeletePrefs ${LANG_SIMPCHINESE} "同时删除本机界面偏好与诊断缓存（%LOCALAPPDATA%\Airhand）"
LangString UninstDeletePrefs ${LANG_ENGLISH} "Also delete local UI preferences and diagnostic logs (%LOCALAPPDATA%\Airhand)"

; ───────────────────────────── Helpers ─────────────────────────────

; Child processes use different console encodings. Log their status in English
; and leave the original result in $0 for the installer's existing checks.
!macro RUN_SETUP_COMMAND LABEL COMMAND
  nsExec::Exec '${COMMAND}'
  Pop $0
  ${If} $0 == "0"
    DetailPrint "${LABEL} - OK"
  ${ElseIf} $0 == "error"
    DetailPrint "${LABEL} - could not start command"
  ${ElseIf} $0 == "timeout"
    DetailPrint "${LABEL} - command timed out"
  ${Else}
    DetailPrint "${LABEL} - exit code $0"
  ${EndIf}
!macroend

Function SkipIfPassive
  ${IfThen} $PassiveMode == 1 ${|} Abort ${|}
FunctionEnd

Function CheckTrayRunning
  Push $0
  StrCpy $AirhandRelaunch 0
  System::Call 'kernel32::OpenEventW(i 0x00100000, i 0, w "Local\Airhand.Quit") p .r0'
  ${If} $0 P<> 0
    StrCpy $AirhandRelaunch 1
    System::Call 'kernel32::CloseHandle(p r0)'
  ${EndIf}
  Pop $0
FunctionEnd

Function CreateDesktopShortcut
  SetShellVarContext all
  CreateShortCut "$DESKTOP\${PRODUCTNAME}.lnk" "$INSTDIR\${LAUNCHERBINARY}" "--console" "${APPDIR}\Airhand.ico" 0
FunctionEnd

Function LaunchConsoleAsUser
  IfFileExists "$PLUGINSDIR\nsis_tauri_utils.dll" +1 0
  ClearErrors
  nsis_tauri_utils::RunAsUser "$INSTDIR\${LAUNCHERBINARY}" "--console"
  ${If} ${Errors}
    Exec '"$INSTDIR\${LAUNCHERBINARY}" --console'
  ${EndIf}
FunctionEnd

Function RelaunchTrayAsUser
  ClearErrors
  nsis_tauri_utils::RunAsUser "$INSTDIR\${LAUNCHERBINARY}" ""
FunctionEnd

Function CleanupLegacyRootPayload
  Push $0
  Push $1
  IfFileExists "$INSTDIR\${MAINBINARY}" 0 cleanup_legacy_root_done
  IfFileExists "${APPDIR}\${MAINBINARY}" 0 cleanup_legacy_root_done

  ; The previous release placed its runtime and resources directly in $INSTDIR.
  ; Preserve user documentation while removing known application payload files.
  RMDir /r "$INSTDIR\Assets"
  RMDir /r "$INSTDIR\terminal"
  RMDir /r "$INSTDIR\vdd"
  RMDir /r "$INSTDIR\usbip"
  Delete "$INSTDIR\*.dll"
  Delete "$INSTDIR\*.winmd"
  Delete "$INSTDIR\*.pri"
  Delete "$INSTDIR\*.xbf"
  Delete "$INSTDIR\Airhand.WinUI.exe"
  Delete "$INSTDIR\createdump.exe"
  Delete "$INSTDIR\RestartAgent.exe"
  Delete "$INSTDIR\Airhand.ico"
  Delete "$INSTDIR\Airhand.WinUI.deps.json"
  Delete "$INSTDIR\Airhand.WinUI.runtimeconfig.json"
  Delete "$INSTDIR\Airhand.WinUI.pdb"
  Delete "$INSTDIR\airhand-test-build.txt"
  Delete "$INSTDIR\Microsoft.UI.Xaml\map.html"
  Delete "$INSTDIR\Microsoft.UI.Xaml\NoiseAsset_256x256_PNG.png"
  RMDir "$INSTDIR\Microsoft.UI.Xaml"

  FindFirst $0 $1 "$INSTDIR\*.*"
cleanup_legacy_culture_loop:
  StrCmp $1 "" cleanup_legacy_culture_done
  ${If} ${FileExists} "$INSTDIR\$1\Microsoft.ui.xaml.dll.mui"
  ${AndIf} ${FileExists} "$INSTDIR\$1\Microsoft.UI.Xaml.Phone.dll.mui"
    Delete "$INSTDIR\$1\Microsoft.ui.xaml.dll.mui"
    Delete "$INSTDIR\$1\Microsoft.UI.Xaml.Phone.dll.mui"
    RMDir "$INSTDIR\$1"
  ${EndIf}
  FindNext $0 $1
  Goto cleanup_legacy_culture_loop
cleanup_legacy_culture_done:
  FindClose $0

cleanup_legacy_root_done:
  Pop $1
  Pop $0
FunctionEnd

; ───────────────────────────── Installer Init ─────────────────────────────

Function .onInit
  ; Ignore any /D= override so every installation uses the protected C: location.
  StrCpy $INSTDIR "${FIXED_INSTALL_DIR}"

  StrCpy $PassiveMode 0
  StrCpy $UpdateMode 0
  StrCpy $NoShortcutMode 0

  ClearErrors
  ${GetOptions} $CMDLINE "/P" $0
  ${IfNot} ${Errors}
    StrCpy $PassiveMode 1
  ${EndIf}

  ClearErrors
  ${GetOptions} $CMDLINE "/UPDATE" $0
  ${IfNot} ${Errors}
    StrCpy $UpdateMode 1
  ${EndIf}

  ClearErrors
  ${GetOptions} $CMDLINE "/NS" $0
  ${IfNot} ${Errors}
    StrCpy $NoShortcutMode 1
  ${EndIf}

  ; 1. Strict x64 Windows 10 (1809+) / Windows 11 check
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastBuild} 17763
    ${If} ${Silent}
    ${OrIf} $PassiveMode == 1
      SetErrorLevel 1150 ; ERROR_OLD_WIN_VERSION
    ${Else}
      MessageBox MB_ICONSTOP "$(MustBeWin10X64)"
    ${EndIf}
    Abort
  ${EndIf}

  SetRegView 64
  SetShellVarContext all

  ; 2. Mandatory Administrator check — strictly refuse non-elevated execution
  UserInfo::GetAccountType
  Pop $0
  ${If} $0 != "Admin"
    ${If} ${Silent}
    ${OrIf} $PassiveMode == 1
      SetErrorLevel 740 ; ERROR_ELEVATION_REQUIRED
    ${Else}
      MessageBox MB_ICONSTOP "$(MustBeAdmin)"
    ${EndIf}
    Abort
  ${EndIf}

  ; Confirm the fixed system-drive location before starting the interactive install.
  ${IfNot} ${Silent}
  ${AndIf} $PassiveMode != 1
    MessageBox MB_YESNO|MB_ICONQUESTION "$(FixedInstallDirConfirm)" IDYES install_path_confirmed
    Abort
    install_path_confirmed:
  ${EndIf}

  ; 3. Detect previous installation
  StrCpy $AirhandExisting ""
  StrCpy $PreviousInstallDir ""
  ReadRegStr $0 HKLM "${UNINSTKEY}" "UninstallString"
  ${If} $0 != ""
    StrCpy $AirhandExisting "AllUsers"
  ${EndIf}
  ReadRegStr $PreviousInstallDir HKLM "${MANUPRODUCTKEY}" ""
  Call CheckTrayRunning
FunctionEnd

; ───────────────────────────── Prerequisite Runtime Checks ─────────────────────────────

Section "-Prerequisites"
  SetRegView 64

  ; .NET is bundled by the Release self-contained publish. Only WebView2 remains external.
  ReadRegStr $4 HKLM "SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\${WEBVIEW2APPGUID}" "pv"
  ${If} $4 == ""
    ReadRegStr $4 HKLM "SOFTWARE\Microsoft\EdgeUpdate\Clients\${WEBVIEW2APPGUID}" "pv"
  ${EndIf}
  ${If} $4 == ""
    ReadRegStr $4 HKCU "SOFTWARE\Microsoft\EdgeUpdate\Clients\${WEBVIEW2APPGUID}" "pv"
  ${EndIf}
  ${If} $4 == ""
  ${AndIf} $UpdateMode != 1
    DetailPrint "Downloading Microsoft Edge WebView2 Runtime bootstrapper..."
    Delete "$TEMP\MicrosoftEdgeWebview2Setup.exe"
    NSISdl::download "https://go.microsoft.com/fwlink/p/?LinkId=2124703" "$TEMP\MicrosoftEdgeWebview2Setup.exe"
    Pop $0
    ${If} $0 == "success"
      DetailPrint "Installing Microsoft Edge WebView2 Runtime..."
      ExecWait '"$TEMP\MicrosoftEdgeWebview2Setup.exe" /silent /install' $1
      Delete "$TEMP\MicrosoftEdgeWebview2Setup.exe"
      ${If} $1 != 0
      ${AndIfNot} ${Silent}
      ${AndIf} $PassiveMode != 1
        MessageBox MB_ICONEXCLAMATION "$(WebView2Failed)" /SD IDOK
      ${EndIf}
    ${Else}
      Delete "$TEMP\MicrosoftEdgeWebview2Setup.exe"
      ${IfNot} ${Silent}
      ${AndIf} $PassiveMode != 1
        MessageBox MB_ICONEXCLAMATION "$(WebView2Failed)" /SD IDOK
      ${EndIf}
    ${EndIf}
  ${EndIf}
SectionEnd

; ───────────────────────────── Main Installation & Registration ─────────────────────────────

Section "Install"
  SetRegView 64
  SetShellVarContext all

  ; Clear upgrade env vars so spawned services/trays never inherit them
  System::Call 'kernel32::SetEnvironmentVariableW(w "AIRHAND_UPGRADE", p 0)'
  System::Call 'kernel32::SetEnvironmentVariableW(w "AIRHAND_INSTALLER_VERSION", p 0)'

  ; 1. Gracefully stop existing Airhand service & tray before overwriting files
  ${If} $PreviousInstallDir != ""
    ${If} ${FileExists} "$PreviousInstallDir\app\${MAINBINARY}"
      DetailPrint "Stopping Airhand from its previous application directory..."
      !insertmacro RUN_SETUP_COMMAND "Stop Airhand from previous application directory" '"$PreviousInstallDir\app\${MAINBINARY}" --stop'
    ${ElseIf} ${FileExists} "$PreviousInstallDir\${MAINBINARY}"
      DetailPrint "Stopping Airhand from its previous installation directory..."
      !insertmacro RUN_SETUP_COMMAND "Stop Airhand from previous directory" '"$PreviousInstallDir\${MAINBINARY}" --stop'
    ${EndIf}
  ${EndIf}
  ${If} ${FileExists} "${APPDIR}\${MAINBINARY}"
    DetailPrint "Stopping existing Airhand service and tray..."
    !insertmacro RUN_SETUP_COMMAND "Stop Airhand service and tray" '"${APPDIR}\${MAINBINARY}" --stop'
  ${ElseIf} ${FileExists} "$INSTDIR\${MAINBINARY}"
    DetailPrint "Stopping Airhand from the previous flat installation..."
    !insertmacro RUN_SETUP_COMMAND "Stop Airhand from previous flat installation" '"$INSTDIR\${MAINBINARY}" --stop'
  ${EndIf}
  ${If} ${FileExists} "$INSTDIR\${LEGACYBINARY}"
    DetailPrint "Stopping legacy Airhand service and tray..."
    !insertmacro RUN_SETUP_COMMAND "Stop legacy Airhand service and tray" '"$INSTDIR\${LEGACYBINARY}" --stop'
  ${EndIf}
  ; Fallback service stop in case previous binary was moved or damaged
  !insertmacro RUN_SETUP_COMMAND "Stop Airhand service (fallback)" '"$SYSDIR\sc.exe" stop Airhand'
  Sleep 800

  ; Clean legacy binary if migrating from Tauri airhand.exe (preserves config.toml!)
  ${If} ${FileExists} "$INSTDIR\${LEGACYBINARY}"
    Delete "$INSTDIR\${LEGACYBINARY}"
  ${EndIf}

  ; 2. Extract full WinUI 3 Release payload (never overwrites existing config.toml)
  !ifndef AIRHAND_DIAGNOSTICS
    ; A regular installer can be overlaid directly on a diagnostics install.
    ${If} ${FileExists} "${APPDIR}\airhand-test-build.txt"
      SetFileAttributes "${APPDIR}\airhand-test-build.txt" NORMAL
      Delete "${APPDIR}\airhand-test-build.txt"
      ${If} ${FileExists} "${APPDIR}\airhand-test-build.txt"
        ${If} ${Silent}
        ${OrIf} $PassiveMode == 1
          SetErrorLevel 32 ; ERROR_SHARING_VIOLATION
        ${Else}
          MessageBox MB_ICONSTOP "$(StillRunningAbort)"
        ${EndIf}
        Abort
      ${EndIf}
    ${EndIf}
    ${If} ${FileExists} "$INSTDIR\airhand-test-build.txt"
      SetFileAttributes "$INSTDIR\airhand-test-build.txt" NORMAL
      Delete "$INSTDIR\airhand-test-build.txt"
    ${EndIf}
  !endif

  ; Keep an installer-level copy as a second guard. The packaging script excludes
  ; config.toml, but restoring here also protects upgrades if a future payload
  ; accidentally contains one.
  StrCpy $ConfigUpgradeBackup "$TEMP\Airhand-config-upgrade.toml.bak"
  StrCpy $ConfigUpgradeSource ""
  Delete "$ConfigUpgradeBackup"
  ${If} ${FileExists} "${APPDIR}\config.toml"
    StrCpy $ConfigUpgradeSource "${APPDIR}\config.toml"
  ${ElseIf} ${FileExists} "$INSTDIR\config.toml"
    StrCpy $ConfigUpgradeSource "$INSTDIR\config.toml"
  ${ElseIf} $PreviousInstallDir != $INSTDIR
  ${AndIf} ${FileExists} "$PreviousInstallDir\app\config.toml"
    StrCpy $ConfigUpgradeSource "$PreviousInstallDir\app\config.toml"
  ${ElseIf} $PreviousInstallDir != $INSTDIR
  ${AndIf} ${FileExists} "$PreviousInstallDir\config.toml"
    StrCpy $ConfigUpgradeSource "$PreviousInstallDir\config.toml"
  ${EndIf}
  ${If} $ConfigUpgradeSource != ""
    CopyFiles /SILENT "$ConfigUpgradeSource" "$ConfigUpgradeBackup"
  ${EndIf}
  SetOutPath "$INSTDIR"
  ClearErrors
  File /r "${PAYLOAD_DIR}\*.*"
  ${If} ${Errors}
    IfFileExists "$ConfigUpgradeBackup" 0 config_restore_failed_done
      ${If} $ConfigUpgradeSource != "${APPDIR}\config.toml"
        Delete "${APPDIR}\config.toml"
      ${EndIf}
      Delete "$ConfigUpgradeSource"
      CopyFiles /SILENT "$ConfigUpgradeBackup" "$ConfigUpgradeSource"
      Delete "$ConfigUpgradeBackup"
    config_restore_failed_done:
    ${If} ${Silent}
    ${OrIf} $PassiveMode == 1
      SetErrorLevel 32 ; ERROR_SHARING_VIOLATION
      Abort
    ${EndIf}
    MessageBox MB_ICONSTOP "$(StillRunningAbort)"
    Abort
  ${EndIf}
  IfFileExists "$ConfigUpgradeBackup" 0 config_restore_success_done
    Delete "${APPDIR}\config.toml"
    CopyFiles /SILENT "$ConfigUpgradeBackup" "${APPDIR}\config.toml"
    ${If} $ConfigUpgradeSource == "$INSTDIR\config.toml"
      Delete "$INSTDIR\config.toml"
    ${EndIf}
    Delete "$ConfigUpgradeBackup"
  config_restore_success_done:

  ; 3. Generate Uninstaller
  WriteUninstaller "$INSTDIR\uninstall.exe"

  ; 4. Record installation metadata & Windows "Installed Apps" (Add/Remove Programs)
  WriteRegStr HKLM "${MANUPRODUCTKEY}" "" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "AllUsers" "1"
  WriteRegStr HKLM "${UNINSTKEY}" "MainBinaryName" "${MAINBINARY}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${PRODUCTNAME}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$\"${APPDIR}\Airhand.ico$\""
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${MANUFACTURER}"
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$\"$INSTDIR$\""
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" "$\"$INSTDIR\uninstall.exe$\""
  WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" "$\"$INSTDIR\uninstall.exe$\" /S"
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" ${ESTIMATEDSIZE}

  ; 5. Register airhand:// Deep-Link URL Protocol (one-click connection invitations)
  WriteRegStr HKLM "${AIRHAND_PROTOCOLKEY}" "" "URL:Airhand Remote Desktop Protocol"
  WriteRegStr HKLM "${AIRHAND_PROTOCOLKEY}" "URL Protocol" ""
  WriteRegStr HKLM "${AIRHAND_PROTOCOLKEY}\DefaultIcon" "" "$\"${APPDIR}\Airhand.ico$\",0"
  WriteRegStr HKLM "${AIRHAND_PROTOCOLKEY}\shell\open\command" "" "$\"$INSTDIR\${LAUNCHERBINARY}$\" --console $\"%1$\""

  ; 6. Register Windows Defender Firewall rules for QUIC P2P direct connections
  DetailPrint "Configuring Windows Firewall rules for Airhand..."
  !insertmacro RUN_SETUP_COMMAND "Remove previous UDP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="Airhand Remote Desktop (UDP)"'
  !insertmacro RUN_SETUP_COMMAND "Remove previous TCP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="Airhand Remote Desktop (TCP)"'
  !insertmacro RUN_SETUP_COMMAND "Remove legacy application firewall rules" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name=all program="$INSTDIR\${LEGACYBINARY}"'
  !insertmacro RUN_SETUP_COMMAND "Add inbound UDP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall add rule name="Airhand Remote Desktop (UDP)" dir=in action=allow program="${APPDIR}\${MAINBINARY}" protocol=UDP enable=yes'
  !insertmacro RUN_SETUP_COMMAND "Add inbound TCP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall add rule name="Airhand Remote Desktop (TCP)" dir=in action=allow program="${APPDIR}\${MAINBINARY}" protocol=TCP enable=yes'

  ; 7. Create Start Menu shortcut (and Desktop shortcut in silent/passive mode)
  ${If} $NoShortcutMode != 1
    CreateShortCut "$SMPROGRAMS\${PRODUCTNAME}.lnk" "$INSTDIR\${LAUNCHERBINARY}" "--console" "${APPDIR}\Airhand.ico" 0
    ${If} $PassiveMode == 1
    ${OrIf} ${Silent}
      Call CreateDesktopShortcut
    ${EndIf}
  ${EndIf}

  ; 8. Clear stale Task Manager startup-disabled block on fresh installation
  ${If} $AirhandExisting == ""
    DeleteRegValue HKLM "${AIRHAND_STARTUPKEY}" "Airhand"
  ${EndIf}

  ; 9. Virtual Display Driver (MttVDD) setup / update before starting service
  ReadRegStr $0 HKLM "${AIRHAND_VDDKEY}" "Instance"
  ${If} $0 != ""
    DetailPrint "Updating Virtual Display Driver..."
    ExecWait '"${APPDIR}\${MAINBINARY}" --install-vdd' $0
  ${Else}
    ReadRegDWORD $1 HKLM "${AIRHAND_VDDKEY}" "Asked"
    ${If} $1 <> 1
    ${AndIfNot} ${Silent}
    ${AndIf} $PassiveMode != 1
      WriteRegDWORD HKLM "${AIRHAND_VDDKEY}" "Asked" 1
      MessageBox MB_YESNO|MB_ICONQUESTION "$(AskVdd)" IDNO vdd_done
      DetailPrint "Installing Virtual Display Driver..."
      ExecWait '"${APPDIR}\${MAINBINARY}" --install-vdd' $0
      ${If} $0 == 1
        MessageBox MB_ICONEXCLAMATION "$(VddFailed)" /SD IDOK
      ${ElseIf} $0 == 3
        MessageBox MB_ICONINFORMATION "$(VddForeign)" /SD IDOK
      ${EndIf}
      vdd_done:
    ${EndIf}
  ${EndIf}

  ; 10. Virtual Gamepad Driver (usbip-win2) optional setup
  !ifdef AIRHAND_USBIP_VERSION
    ${If} ${AtLeastBuild} 18362
      ReadRegStr $1 HKLM "${AIRHAND_USBIP_UNINSTKEY}" "UninstallString"
      ${If} $1 == ""
        SetRegView 32
        ReadRegStr $1 HKLM "${AIRHAND_USBIP_UNINSTKEY}" "UninstallString"
        SetRegView 64
      ${EndIf}
      ${If} $1 == ""
        StrCpy $2 0
        ClearErrors
        ${GetOptions} $CMDLINE "/USBIP" $3
        ${IfNot} ${Errors}
          StrCpy $2 1
        ${ElseIfNot} ${Silent}
        ${AndIf} $PassiveMode != 1
          MessageBox MB_YESNO|MB_ICONQUESTION "$(AskUsbip)" IDNO usbip_skip
          StrCpy $2 1
          usbip_skip:
        ${EndIf}
        ${If} $2 == 1
          DetailPrint "Installing usbip-win2 ${AIRHAND_USBIP_VERSION} (virtual gamepad driver)..."
          InitPluginsDir
          File "/oname=$PLUGINSDIR\usbip-win2-setup.exe" "${AIRHAND_USBIP_SETUP}"
          ClearErrors
          ExecWait '"$PLUGINSDIR\usbip-win2-setup.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /COMPONENTS=main,client' $0
          Delete "$PLUGINSDIR\usbip-win2-setup.exe"
          ${If} $0 != 0
          ${AndIf} $0 != 2
          ${AndIf} $0 != 5
            MessageBox MB_ICONEXCLAMATION "$(UsbipFailed)" /SD IDOK
          ${EndIf}
        ${EndIf}
      ${EndIf}
    ${EndIf}
  !endif

  ; 11. Register and start the Airhand Windows System Service + HKLM\...\Run autostart
  DetailPrint "Registering and starting the Airhand Windows Service..."
  !insertmacro RUN_SETUP_COMMAND "Register and start Airhand service" '"${APPDIR}\${MAINBINARY}" --install'
  ${If} $0 != 0
    ${If} ${Silent}
    ${OrIf} $PassiveMode == 1
      SetErrorLevel $0
    ${Else}
      MessageBox MB_ICONEXCLAMATION "$(ServiceInstallFailed)" /SD IDOK
    ${EndIf}
  ${EndIf}

  Call CleanupLegacyRootPayload

  ; 12. Relaunch background tray as logged-in user if it was running before upgrade
  ${If} $AirhandRelaunch == 1
    Call RelaunchTrayAsUser
  ${EndIf}

  ${If} $PassiveMode == 1
    SetAutoClose true
  ${EndIf}
SectionEnd

Function .onInstSuccess
  ${If} $PassiveMode == 1
  ${OrIf} ${Silent}
    ClearErrors
    ${GetOptions} $CMDLINE "/R" $0
    ${IfNot} ${Errors}
      Call RelaunchTrayAsUser
    ${EndIf}
  ${EndIf}
FunctionEnd

; ───────────────────────────── Uninstaller ─────────────────────────────

Function un.onInit
  SetRegView 64
  SetShellVarContext all
  StrCpy $PassiveMode 0
  StrCpy $UpdateMode 0
  StrCpy $AirhandRemoveVdd 0
  StrCpy $DeleteUserPrefsState 0

  ClearErrors
  ${GetOptions} $CMDLINE "/P" $0
  ${IfNot} ${Errors}
    StrCpy $PassiveMode 1
  ${EndIf}

  ClearErrors
  ${GetOptions} $CMDLINE "/UPDATE" $0
  ${IfNot} ${Errors}
    StrCpy $UpdateMode 1
  ${EndIf}

  ; Strict Administrator requirement for uninstallation as well
  UserInfo::GetAccountType
  Pop $0
  ${If} $0 != "Admin"
    ${If} ${Silent}
    ${OrIf} $PassiveMode == 1
      SetErrorLevel 740 ; ERROR_ELEVATION_REQUIRED
    ${Else}
      MessageBox MB_ICONSTOP "$(MustBeAdminUninstall)"
    ${EndIf}
    Abort
  ${EndIf}
FunctionEnd

Function un.AirhandVddPage
  StrCpy $AirhandRemoveVdd 0
  ${If} ${Silent}
  ${OrIf} $PassiveMode == 1
  ${OrIf} $UpdateMode == 1
    Abort
  ${EndIf}
  ReadEnvStr $0 AIRHAND_UPGRADE
  ${If} $0 == "1"
    Abort
  ${EndIf}
  ReadRegStr $0 HKLM "${AIRHAND_VDDKEY}" "Instance"
  ${If} $0 == ""
    Abort
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "$(VddUninstTitle)" "$(VddUninstSub)"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateLabel} 0 0 100% 56u "$(VddUninstBody)"
  Pop $0
  ${NSD_CreateCheckbox} 0 66u 100% 14u "$(VddUninstCheck)"
  Pop $AirhandVddCheckbox
  nsDialogs::Show
FunctionEnd

Function un.AirhandVddPageLeave
  ${NSD_GetState} $AirhandVddCheckbox $AirhandRemoveVdd
FunctionEnd

Function un.AirhandConfirmPage
  ${If} ${Silent}
  ${OrIf} $PassiveMode == 1
  ${OrIf} $UpdateMode == 1
    Abort
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "$(UninstConfirmTitle)" "$(UninstConfirmSub)"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateLabel} 0 0 100% 56u "$(UninstConfirmBody)"
  Pop $0
  ${NSD_CreateCheckbox} 0 68u 100% 14u "$(UninstDeletePrefs)"
  Pop $DeleteUserPrefsCheckbox
  nsDialogs::Show
FunctionEnd

Function un.AirhandConfirmPageLeave
  ${NSD_GetState} $DeleteUserPrefsCheckbox $DeleteUserPrefsState
FunctionEnd

Section "Uninstall"
  SetRegView 64
  SetShellVarContext all

  ; 1. Stop & delete Airhand Windows Service, recover virtual display, and stop tray
  DetailPrint "Stopping and unregistering Airhand service..."
  ${If} ${FileExists} "${APPDIR}\${MAINBINARY}"
    !insertmacro RUN_SETUP_COMMAND "Unregister Airhand service" '"${APPDIR}\${MAINBINARY}" --uninstall'
  ${ElseIf} ${FileExists} "$INSTDIR\${MAINBINARY}"
    !insertmacro RUN_SETUP_COMMAND "Unregister Airhand service" '"$INSTDIR\${MAINBINARY}" --uninstall'
  ${Else}
    StrCpy $0 1
  ${EndIf}
  ${If} $0 != 0
    !insertmacro RUN_SETUP_COMMAND "Stop Airhand service (fallback)" '"$SYSDIR\sc.exe" stop Airhand'
    Sleep 2500
    !insertmacro RUN_SETUP_COMMAND "Delete Airhand service (fallback)" '"$SYSDIR\sc.exe" delete Airhand'
    DeleteRegValue HKLM "${AIRHAND_RUNKEY}" "Airhand"
  ${EndIf}

  ; 2. Optional Virtual Display Driver removal before deleting binaries
  ${If} $AirhandRemoveVdd == ${BST_CHECKED}
  ${AndIf} ${FileExists} "${APPDIR}\${MAINBINARY}"
    DetailPrint "Removing Virtual Display Driver..."
    !insertmacro RUN_SETUP_COMMAND "Remove Virtual Display Driver" '"${APPDIR}\${MAINBINARY}" --uninstall-vdd'
  ${ElseIf} $AirhandRemoveVdd == ${BST_CHECKED}
  ${AndIf} ${FileExists} "$INSTDIR\${MAINBINARY}"
    DetailPrint "Removing Virtual Display Driver..."
    !insertmacro RUN_SETUP_COMMAND "Remove Virtual Display Driver" '"$INSTDIR\${MAINBINARY}" --uninstall-vdd'
  ${EndIf}

  ; 3. Remove firewall rules & airhand:// URL protocol
  !insertmacro RUN_SETUP_COMMAND "Remove UDP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="Airhand Remote Desktop (UDP)"'
  !insertmacro RUN_SETUP_COMMAND "Remove TCP firewall rule" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="Airhand Remote Desktop (TCP)"'
  !insertmacro RUN_SETUP_COMMAND "Remove application firewall rules" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name=all program="${APPDIR}\${MAINBINARY}"'
  !insertmacro RUN_SETUP_COMMAND "Remove previous application firewall rules" '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name=all program="$INSTDIR\${MAINBINARY}"'
  DeleteRegKey HKLM "${AIRHAND_PROTOCOLKEY}"

  ; 4. Remove shortcuts & Add/Remove Programs entries
  ${If} $UpdateMode != 1
    Delete "$SMPROGRAMS\${PRODUCTNAME}.lnk"
    Delete "$DESKTOP\${PRODUCTNAME}.lnk"
    SetShellVarContext current
    Delete "$DESKTOP\${PRODUCTNAME}.lnk"
    DeleteRegValue HKCU "${AIRHAND_RUNKEY}" "Airhand"
    SetShellVarContext all
  ${EndIf}
  DeleteRegKey HKLM "${UNINSTKEY}"

  ; 5. Determine whether this is a real uninstall vs an in-place upgrade
  ReadEnvStr $0 AIRHAND_UPGRADE
  ReadEnvStr $1 AIRHAND_INSTALLER_VERSION
  ${If} $1 == "${VERSION}"
    StrCpy $0 ""
  ${EndIf}

  ; Remove installed program files while preserving config.toml during upgrades
  ${If} $UpdateMode == 1
  ${OrIf} $0 == "1"
    ; Upgrade: preserve config.toml, rename/copy safety
    IfFileExists "${APPDIR}\config.toml" 0 +2
      CopyFiles /SILENT "${APPDIR}\config.toml" "$TEMP\airhand-upgrade-config.toml.bak"
    RMDir /r "${APPDIR}"
    IfFileExists "$TEMP\airhand-upgrade-config.toml.bak" 0 +3
      CreateDirectory "${APPDIR}"
      CopyFiles /SILENT "$TEMP\airhand-upgrade-config.toml.bak" "${APPDIR}\config.toml"
      Delete "$TEMP\airhand-upgrade-config.toml.bak"
  ${Else}
    ; Genuine uninstall removes Airhand files and leaves user documentation in place.
    RMDir /r "${APPDIR}"
    Delete "$INSTDIR\${LAUNCHERBINARY}"
    Delete "$INSTDIR\uninstall.exe"
    RMDir "$INSTDIR"
    DeleteRegKey HKLM "${MANUPRODUCTKEY}"
    DeleteRegValue HKLM "${AIRHAND_STARTUPKEY}" "Airhand"
    ReadRegStr $2 HKLM "${AIRHAND_VDDKEY}" "Instance"
    ${If} $2 == ""
      DeleteRegKey HKLM "${AIRHAND_VDDKEY}"
    ${EndIf}
    DeleteRegKey /ifempty HKLM "${MANUKEY}"
    DeleteRegKey /ifempty HKLM "${AIRHAND_USERKEY}"
    SetShellVarContext current
    DeleteRegKey /ifempty HKCU "${MANUPRODUCTKEY}"
    DeleteRegKey /ifempty HKCU "${MANUKEY}"
    DeleteRegKey /ifempty HKCU "${AIRHAND_USERKEY}"
    ${If} $DeleteUserPrefsState == ${BST_CHECKED}
      RMDir /r "$LOCALAPPDATA\Airhand"
    ${EndIf}
    SetShellVarContext all
  ${EndIf}

  ; 6. Clean any stale terminal WebView2 temp directories
  FindFirst $1 $2 "$TEMP\Airhand.WinUI.Terminal-*"
  ${DoWhile} $2 != ""
    RMDir /r "$TEMP\$2"
    FindNext $1 $2
  ${Loop}
  FindClose $1

  ${If} $PassiveMode == 1
  ${OrIf} $UpdateMode == 1
    SetAutoClose true
  ${EndIf}
SectionEnd
