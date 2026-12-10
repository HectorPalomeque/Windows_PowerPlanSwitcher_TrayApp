using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

static partial class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string cls, string title);

    private static bool IsTrayReady()
    {
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return false;
        IntPtr tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        return tray != IntPtr.Zero;
    }

    private const string ElevatedTaskName = "SwitchPowerTray Elevated";

    internal static bool IsRunningElevated()
    {
        try
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool RunElevatedTask()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = "/Run /TN \"" + ElevatedTaskName + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (Process p = Process.Start(psi))
            {
                if (p == null) return false;
                p.WaitForExit(3000);
                return p.ExitCode == 0;
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool InstallElevatedTask(bool startAtLogon)
    {
        string exePath = Application.ExecutablePath;
        string escapedExe = System.Security.SecurityElement.Escape(exePath);
        string workingDirectory = Application.StartupPath;
        string escapedWorkingDirectory = System.Security.SecurityElement.Escape(workingDirectory);
        string accountSid;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) accountSid = identity.User.Value;

        try
        {
            // Register the persistent elevated tray task from explicit XML so
            // the task has no AC/battery restrictions. This is important on
            // laptops: the tray must continue running when AC is unplugged and
            // it must also remain launchable while already on battery power.
            string taskXml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>SwitchPowerTray elevated tray task.</Description></RegistrationInfo>" +
                "<Triggers><LogonTrigger><Enabled>" + (startAtLogon ? "true" : "false") + "</Enabled><UserId>" + accountSid + "</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\">" +
                    "<UserId>" + accountSid + "</UserId>" +
                    "<LogonType>InteractiveToken</LogonType>" +
                    "<RunLevel>HighestAvailable</RunLevel>" +
                "</Principal></Principals>" +
                "<Settings>" +
                    "<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                    "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                    "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                    "<AllowHardTerminate>true</AllowHardTerminate>" +
                    "<StartWhenAvailable>true</StartWhenAvailable>" +
                    "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>" +
                    "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                    "<AllowStartOnDemand>true</AllowStartOnDemand>" +
                    "<Enabled>true</Enabled>" +
                    "<Hidden>true</Hidden>" +
                    "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>" +
                    "<Priority>7</Priority>" +
                "</Settings>" +
                "<Actions Context=\"Author\"><Exec>" +
                    "<Command>" + escapedExe + "</Command>" +
                    "<Arguments>/elevated-tray</Arguments>" +
                    "<WorkingDirectory>" + escapedWorkingDirectory + "</WorkingDirectory>" +
                "</Exec></Actions>" +
                "</Task>";

            if (!RegisterNewStartupTask(taskXml)) return false;
            StartupState registered = CurrentStartup();
            return registered.OwnTask && registered.TaskEnabled && registered.TaskDemandCapable &&
                registered.TaskRunsAtLogon == startAtLogon;
        }
        catch
        {
            return false;
        }
    }

    internal static int ApplyEnergySaverPolicyAsElevated(bool enable)
    {
        const string policyPath = @"SOFTWARE\Policies\Microsoft\Power\EnergySaver";
        const string policyValue = "EnableEnergySaver";

        try
        {
            if (enable)
            {
                using (RegistryKey key = Registry.LocalMachine.CreateSubKey(policyPath, true))
                {
                    if (key == null) return 10;
                    object previous = key.GetValue(policyValue, null);
                    if (previous != null && Convert.ToInt32(previous) == 1) return 0;
                    key.SetValue(policyValue, 1, RegistryValueKind.DWord);
                }
            }
            else
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(policyPath, true))
                {
                    if (key == null) return 0;
                    if (key != null)
                    {
                        if (key.GetValue(policyValue, null) == null) return 0;
                        key.DeleteValue(policyValue, false);
                    }
                }
            }

            string gpupdate = Path.Combine(Environment.SystemDirectory, "gpupdate.exe");
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = gpupdate,
                Arguments = "/target:computer /force /wait:0",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using (Process p = Process.Start(psi))
            {
                if (p == null) return 11;
                // /wait:0 intentionally means we do not block the tray or the
                // special-mode worker while Windows refreshes policy. The
                // registry policy write above is already complete, and the
                // latest requested mode will be reconciled independently.
                return 0;
            }
        }
        catch (UnauthorizedAccessException) { return 5; }
        catch (Exception) { return 1; }
    }

    private static void WaitForExplorerAndTray(int timeoutMs)
    {
        int start = Environment.TickCount;
        while (Process.GetProcessesByName("explorer").Length == 0)
        {
            if (Environment.TickCount - start > timeoutMs) break;
            Thread.Sleep(300);
        }
        while (!IsTrayReady())
        {
            if (Environment.TickCount - start > timeoutMs) break;
            Thread.Sleep(300);
        }
    }

    private static void ManageLogFile()
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "SwitchPowerTray.log");
            if (File.Exists(logPath))
            {
                long length = new FileInfo(logPath).Length;
                if (length > 1024 * 1024) // If larger than 1 MB
                {
                    File.Copy(logPath, logPath + ".old", true);
                    File.Delete(logPath);
                }
            }
        }
        catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args != null && args.Length == 1 && args[0] == "/self-test")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Environment.ExitCode = TrayContext.RunReviewSelfTest();
            return;
        }
        if (args != null && args.Length == 1 && args[0] == "/preview")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Environment.ExitCode = TrayContext.RunWizardPreview();
            return;
        }

        if (args != null && args.Length == 1 && args[0] == "/plans-preview")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Environment.ExitCode = TrayContext.RunPlansPreview();
            return;
        }

        // UAC helpers must run as the same account as the tray. They never run the tray themselves.
        if (args != null && args.Length == 2 && CmdFlag(args[0], "/install-elevated"))
        {
            try { Environment.ExitCode = SameRequestingSid(args[1]) && InstallDemandLauncher() ? 0 : 1; }
            catch { Environment.ExitCode = 1; }
            return;
        }

        if (args != null && args.Length == 3 && CmdFlag(args[0], "/set-startup"))
        {
            try
            {
                bool known = CmdFlag(args[1], "on") || CmdFlag(args[1], "off");
                Environment.ExitCode = known && SameRequestingSid(args[2]) && SetStartupElevated(CmdFlag(args[1], "on")) ? 0 : 1;
            }
            catch { Environment.ExitCode = 1; }
            return;
        }

        if (args != null && args.Length >= 2 &&
            string.Equals(args[0], "/elevated-energy-policy", StringComparison.OrdinalIgnoreCase))
        {
            int rc = ApplyEnergySaverPolicyAsElevated(
                string.Equals(args[1], "enable", StringComparison.OrdinalIgnoreCase));
            Environment.ExitCode = rc;
            return;
        }

        bool elevated = IsRunningElevated();
        bool throughTask = args != null && args.Length > 0 && CmdFlag(args[0], "/elevated-tray");
        if (!elevated && !throughTask && (args == null || args.Length == 0))
        {
            if (CanStartInstalledTask() && RunElevatedTask()) return;

            bool mayCreate = false;
            try
            {
                StartupState startup = CurrentStartup();
                mayCreate = !startup.HasTask && !startup.LegacyForeign;
            }
            catch { }
            if (mayCreate)
            {
                DialogResult answer = MessageBox.Show(
                    "Allow elevated manual launches of Switch Power Plan?\r\n\r\n" +
                    "Windows will ask for administrator approval once. This does not enable Start with Windows unless an existing application startup entry is already enabled.",
                    "Switch Power Plan Tray", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    try { if (RequestStartupOperation("/install-elevated") && RunElevatedTask()) return; }
                    catch { /* Canceled elevation leaves manual launch available. */ }
                }
            }
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, "Global\\SwitchPowerTray_SingleInstanceMutex", out createdNew))
        {
            if (!createdNew)
            {
                // App is already running, exit silently
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            ManageLogFile();
            if (elevated) MigrateDuplicateStartupOnce();

            // Global shutdown guards
            SystemEvents.SessionEnding += (s, e) => TrayContext.BeginShutdown("Program.SessionEnding");
            SystemEvents.SessionEnded += (s, e) => TrayContext.BeginShutdown("Program.SessionEnded");
            AppDomain.CurrentDomain.ProcessExit += (s, e) => TrayContext.BeginShutdown("Program.ProcessExit");

            Application.ThreadException += (s, e) => TrayContext.LogAndShow("ThreadException", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                TrayContext.LogAndShow("UnhandledException", e.ExceptionObject as Exception);

            try
            {
                WaitForExplorerAndTray(7000);
                bool debug = (args != null && args.Length > 0 && string.Equals(args[0], "/debug", StringComparison.OrdinalIgnoreCase));
                Application.Run(new TrayContext(debug));
            }
            catch (Exception ex)
            {
                TrayContext.LogAndShow("MainCatch", ex);
            }
        }
    }
}

public sealed partial class TrayContext : ApplicationContext
{
    // === PowrProf interop ===
    private const uint ACCESS_SCHEME = 16;
    private const uint ERROR_NO_MORE_ITEMS = 259;

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr RootPowerKey, IntPtr SchemeGuid, IntPtr SubGroupOfPowerSettingsGuid, uint AccessFlags, uint Index, IntPtr Buffer, ref uint BufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadFriendlyName(IntPtr RootPowerKey, ref Guid SchemeGuid, IntPtr SubGroupOfPowerSettingsGuid, IntPtr PowerSettingGuid, IntPtr Buffer, ref uint BufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterForEffectivePowerModeNotifications(uint Version, EffectivePowerModeCallback Callback, IntPtr Context, out IntPtr RegistrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid PowerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid PowerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid PowerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid PowerModeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterFromEffectivePowerModeNotifications(IntPtr RegistrationHandle);

    private delegate void EffectivePowerModeCallback(int Mode, IntPtr Context);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadACValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, out uint AcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadDCValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, out uint DcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteACValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, uint AcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteDCValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, uint DcValueIndex);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out ProcessIoCounters lpIoCounters);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool bOrder, uint ulAf, int tableClass, uint reserved);

    private const uint AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll") ]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    private const int SW_RESTORE = 9;
    private const uint WM_SETREDRAW = 0x000B;
    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ERASE = 0x0004;
    private const uint RDW_UPDATENOW = 0x0100;
    private const uint RDW_ALLCHILDREN = 0x0080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool Hibernate, bool ForceCritical, bool DisableWakeEvent);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left; public int Top; public int Right; public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComboBoxInfo
    {
        public int cbSize;
        public Rect rcItem;
        public Rect rcButton;
        public int stateButton;
        public IntPtr hwndCombo;
        public IntPtr hwndItem;
        public IntPtr hwndList;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetComboBoxInfo(IntPtr hwndCombo, ref ComboBoxInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point pt);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint LB_ITEMFROMPOINT = 0x01A9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out UIntPtr result);

    private const uint WM_SYSCOMMAND = 0x0112;
    private static readonly UIntPtr SC_MONITORPOWER = new UIntPtr(0xF170);
    private static readonly IntPtr MONITOR_POWER_OFF = new IntPtr(2);
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    // Subgroup + setting GUIDs
    private static readonly Guid SUB_BUTTONS = new Guid("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static readonly Guid SET_PBUTTON = new Guid("7648efa3-dd9c-4e3e-b566-50f929386280");
    private static readonly Guid SET_SBUTTON = new Guid("96996bc0-ad50-47ec-923b-6f41874dd9eb");
    private static readonly Guid SET_LID = new Guid("5ca83367-6e45-459f-a27b-476b1d01c936");
    private static readonly Guid SUB_VIDEO = new Guid("7516b95f-f776-4464-8c53-06167f40cc99");
    private static readonly Guid SUB_SLEEP = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid SET_VIDEOIDLE = new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
    private static readonly Guid SET_VIDEOCONLOCK = new Guid("8ec4b3a5-6868-48c2-be75-4f3044be88a7");
    private static readonly Guid SET_SLEEPIDLE = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    private static readonly Guid SET_HIBERNATEIDLE = new Guid("9d7815a6-7ee4-497e-8888-515a05f02364");
    private static readonly Guid SET_UNATTENDSLEEP = new Guid("7bc4a2f9-d8fc-4469-b07b-33eb785aaca0");

    // Managed built-in power schemes created by SwitchPowerTray when missing.
    // These GUIDs are deterministic for the app so re-launches never create duplicates.
    private static readonly Guid MANAGED_ALWAYS_ON = new Guid("03b25512-e812-45ae-b15f-f3d257f19bd6");
    private static readonly Guid MANAGED_DESKTOP_DOCK = new Guid("a30c6ddc-23dc-43cb-9a36-90a07ae999e8");
    private static readonly Guid MANAGED_LAPTOP = new Guid("c9500eed-7461-4557-ac04-efda065f31b0");
    private static readonly Guid MANAGED_ENERGY_SAVING = new Guid("9e437415-0f01-4df6-8e22-ed7575fac4b3");
    private static readonly Guid MANAGED_BALANCED = new Guid("8ff9a948-64f6-4079-ad16-189978fb39f2");
    private static readonly Guid MANAGED_MOON = new Guid("14a99604-09ee-4ad7-9e04-6839239ac89d");

    private static readonly Guid WINDOWS_BALANCED_TEMPLATE = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static readonly Guid POWER_MODE_BEST_EFFICIENCY = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid POWER_MODE_BALANCED = Guid.Empty;

    private enum ButtonLidAction : uint { DoNothing = 0, Sleep = 1, Hibernate = 2, Shutdown = 3 }
    private enum UiLanguage { English, Spanish }
    private UiLanguage uiLanguage = UiLanguage.English;
    private bool languageLoadedFromConfig = false;

    private string L(string en, string es) { return (uiLanguage == UiLanguage.Spanish ? es : en); }

    private const string RES_DESKTOP_DARK = "Icon.Desktop.Dark.ico";
    private const string RES_DESKTOP_LIGHT = "Icon.Desktop.Light.ico";
    private const string RES_LAPTOP_DARK = "Icon.Laptop.Dark.ico";
    private const string RES_LAPTOP_LIGHT = "Icon.Laptop.Light.ico";
    private const string RES_BOLT_DARK = "Icon.Bolt.Dark.ico";
    private const string RES_BOLT_LIGHT = "Icon.Bolt.Light.ico";
    private const string RES_BOLT_ACTIVE_DARK = "Icon.BoltActive.Dark.ico";
    private const string RES_BOLT_ACTIVE_LIGHT = "Icon.BoltActive.Light.ico";
    private const string RES_MOON_DARK = "Icon.Moon.Dark.ico";
    private const string RES_MOON_LIGHT = "Icon.Moon.Light.ico";
    private const string RES_BALANCED_DARK = "Icon.Balanced.Dark.ico";
    private const string RES_BALANCED_LIGHT = "Icon.Balanced.Light.ico";
    private const string RES_ENERGYSAVE_DARK = "Icon.EnergySave.Dark.ico";
    private const string RES_ENERGYSAVE_LIGHT = "Icon.EnergySave.Light.ico";

    internal const string AppId = "SwitchPowerTray";
    internal const string ShortcutName = "Switch Power Plan Tray.lnk";

    private static readonly string ConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SwitchPowerTray");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.txt");
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "SwitchPowerTray.log");

    private readonly NotifyIcon tray;
    private readonly bool debug;
    private static volatile bool _blockLaunch = false;
    private enum IconSet { Auto, Light, Dark }
    private IconSet iconSetPref = IconSet.Auto;

    private sealed class SlotConfig
    {
        public char Key;
        public string Guid = "";
        public string LightIconPath = "";
        public string DarkIconPath = "";
        // Whether this slot participates in left-click Toggle cycling.
        // Legacy configurations default to true to preserve existing behavior.
        public bool CycleEnabled = true;
    }

    private readonly SortedDictionary<char, SlotConfig> slots = new SortedDictionary<char, SlotConfig>();
    // User-defined left-click cycling order.
    private readonly List<char> cycleOrder = new List<char>();
    private Icon exeIcon, lastIcon;
    private readonly Dictionary<string, Icon> icons = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Icon> fileIcons = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _dataActivityDnsCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private DateTime _dataActivityRecentPathScanUtc = DateTime.MinValue;
    private readonly List<string> _dataActivityRecentPaths = new List<string>();

    private enum TemporaryAlwaysOnTrigger { Window, Process, DataActivity, Duration }
    private enum TemporaryDataActivityDirection { Read, Write, ReadWrite }
    private enum TemporaryDataActivityScope { SelectedProcess, SelectedFamily, SnapshotAll, FamilyAndSnapshot }

    private struct ProcessIoSnapshot
    {
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
    }

    private enum TemporaryProcessMonitorMode
    {
        ProcessFamily,
        SnapshotSelected,
        SnapshotAll,
        SnapshotFamily,
        SnapshotFamilyAndAll
    }
    private enum TemporaryEndAction { ReturnToSlot, Lock, Sleep, Hibernate, ShutDown, Restart, Nothing }

    private sealed class WindowTarget
    {
        public IntPtr Handle;
        public int ProcessId;
        public string Title;
        public string ProcessName;
        public string Display;
        public override string ToString() { return Display; }
    }

    private sealed class ProcessTarget
    {
        public int ProcessId;
        public string ProcessName;
        public string RelatedInfo;
        public string Display;
        public override string ToString() { return Display; }
    }

    private sealed class DataActivityTarget
    {
        public int ProcessId;
        public string ProcessName;
        public double ReadBytesPerSecond;
        public double WriteBytesPerSecond;
        public DateTime LastSeenUtc;
        public string SourceContext;
        public string DestinationContext;
        public string Display;
        public override string ToString() { return Display; }
    }

    private bool _temporaryAlwaysOnActive;
    private TemporaryAlwaysOnTrigger _temporaryTrigger;
    private IntPtr _temporaryWindowHandle = IntPtr.Zero;
    private int _temporaryProcessId;
    private string _temporaryProcessName = "";
    private TemporaryProcessMonitorMode _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.ProcessFamily;
    private TemporaryDataActivityDirection _temporaryDataActivityDirection = TemporaryDataActivityDirection.ReadWrite;
    private TemporaryDataActivityScope _temporaryDataActivityScope = TemporaryDataActivityScope.SelectedFamily;
    private double _temporaryDataActivityThresholdBytesPerSecond = 64 * 1024;
    private int _temporaryDataActivityQuietSeconds = 5;
    private enum TransferPhase { Waiting, Active, Quiet, NoReading }
    private TransferPhase _transferPhase;
    private bool _temporaryDataActivityHasSeenActivity;
    private DateTime _temporaryDataActivityLastActiveUtc = DateTime.MinValue;
    private DateTime _temporaryDataActivityLastSampleUtc = DateTime.MinValue;
    private readonly Dictionary<int, ProcessIoSnapshot> _temporaryDataActivityPreviousIo = new Dictionary<int, ProcessIoSnapshot>();
    private readonly HashSet<int> _temporarySnapshotProcessIds = new HashSet<int>();
    // Grace period for multi-process applications that briefly have no matching
    // process while replacing/restarting browser/helper processes.
    private DateTime _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
    private const int TemporaryProcessFamilyGraceMilliseconds = 2500;
    private string _temporaryReturnGuid = "";
    private char _temporaryReturnSlot = '\0';
    private TemporaryEndAction _temporaryEndAction = TemporaryEndAction.ReturnToSlot;
    private string _temporaryTriggerDescription = "";
    private System.Windows.Forms.Timer _temporaryAlwaysOnTimer;
    private bool _temporaryDisplayOffEnabled;
    private int _temporaryDisplayOffDelayMinutes;
    private bool _temporaryDisplayOffTriggered;
    private DateTime _temporaryDisplayOffDueLocal;

    private string activeGuid = "";
    private List<Plan> plans = new List<Plan>();

    private sealed class Plan
    {
        public string Guid;
        public string Name;
        public bool IsActive;
        public override string ToString() { return Name + " (" + Guid + (IsActive ? ", Active" : "") + ")"; }
    }

    private struct AssignTagDynamic
    {
        public char SlotKey;
        public string Guid;
        public AssignTagDynamic(char s, string g) { SlotKey = s; Guid = g; }
    }

    private bool _busy;
    private ContextMenuStrip _openContextMenu;

    // User-configured Windows 11 Power Mode values saved when entering
    // Energy Saving, so leaving the mode can restore the previous user choice.
    private Guid _savedAcPowerMode = Guid.Empty;
    private Guid _savedDcPowerMode = Guid.Empty;
    private bool _savedPowerModesForEnergyMode;
    private readonly object _specialModeLock = new object();
    private bool _specialModeWorkerRunning;
    private bool _specialModeRequestPending;
    private bool _nightLightEnabledByApp;
    private IntPtr powerNotifyHandle = IntPtr.Zero;
    private EffectivePowerModeCallback _powerModeCallback;
    private readonly Control _syncControl;

    // === Event Watchers ===
    private sealed class SystemEventWatcher : NativeWindow, IDisposable
    {
        private const int WM_SETTINGCHANGE = 0x001A;
        private readonly Action _onThemeChange;
        private readonly Action _onTaskbarCreated;
        private readonly Action _onSettingsChanged;
        private readonly Action<int> _onDisplayStateChanged;
        private readonly Action _onInputSuspended, _onInputRestored;
        private bool _sessionNotifications;
        private readonly uint _wmTaskbarCreated;
        private IntPtr _displayNotification;
        private Guid _displaySetting;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr window);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);

        public SystemEventWatcher(Action onThemeChange, Action onTaskbarCreated, Action onSettingsChanged, Action<int> onDisplayStateChanged,
            Action onInputSuspended, Action onInputRestored)
        {
            _onThemeChange = onThemeChange;
            _onTaskbarCreated = onTaskbarCreated;
            _onSettingsChanged = onSettingsChanged;
            _onDisplayStateChanged = onDisplayStateChanged;
            _onInputSuspended = onInputSuspended; _onInputRestored = onInputRestored;
            CreateHandle(new CreateParams());
            _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");
            try
            {
                // Session display status is intended for interactive user applications.
                _displaySetting = new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
                _displayNotification = RegisterPowerSettingNotification(Handle, ref _displaySetting, 0);
                if (_displayNotification == IntPtr.Zero)
                {
                    _displaySetting = new Guid("02731015-4510-4526-99e6-e5a17ebd1aea");
                    _displayNotification = RegisterPowerSettingNotification(Handle, ref _displaySetting, 0);
                }
            }
            catch { }
            EnsureSessionNotifications();
        }

        public void EnsureSessionNotifications()
        {
            if (_sessionNotifications || Handle == IntPtr.Zero) return;
            try { _sessionNotifications = WTSRegisterSessionNotification(Handle, 0); } catch { }
        }

        public bool HasDisplayNotifications { get { return _displayNotification != IntPtr.Zero; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_SETTINGCHANGE)
            {
                if (_onSettingsChanged != null) _onSettingsChanged();
                string area = m.LParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(m.LParam);
                if (area == "ImmersiveColorSet" && _onThemeChange != null) _onThemeChange();
            }
            else if (m.Msg == _wmTaskbarCreated && _wmTaskbarCreated != 0)
            {
                if (_onTaskbarCreated != null) _onTaskbarCreated();
            }
            else if (m.Msg == 0x0218)
            {
                long change = m.WParam.ToInt64();
                if (change == 4 && _onInputSuspended != null) _onInputSuspended();
                else if ((change == 0x12 || change == 7 || change == 6) && _onInputRestored != null) _onInputRestored();
                // POWERBROADCAST_SETTING: GUID, DWORD length, then DWORD display state.
                if (change == 0x8013 && m.LParam != IntPtr.Zero)
                {
                    Guid setting = (Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid));
                    if (setting == _displaySetting && Marshal.ReadInt32(m.LParam, 16) == 4 && _onDisplayStateChanged != null)
                        _onDisplayStateChanged(Marshal.ReadInt32(m.LParam, 20));
                }
            }
            else if (m.Msg == 0x02B1)
            {
                long change = m.WParam.ToInt64();
                if ((change == 7 || change == 2 || change == 4 || change == 6) && _onInputSuspended != null) _onInputSuspended();
                else if ((change == 8 || change == 5 || change == 1 || change == 3 || change == 0xF) && _onInputRestored != null) _onInputRestored();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_sessionNotifications) { WTSUnRegisterSessionNotification(Handle); _sessionNotifications = false; }
            if (_displayNotification != IntPtr.Zero)
            {
                UnregisterPowerSettingNotification(_displayNotification);
                _displayNotification = IntPtr.Zero;
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private sealed class EndSessionWatcher : NativeWindow, IDisposable
    {
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION = 0x0016;

        public EndSessionWatcher() { CreateHandle(new CreateParams()); }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_QUERYENDSESSION || m.Msg == WM_ENDSESSION) TrayContext.BeginShutdown("WM_ENDSESSION");
            base.WndProc(ref m);
        }

        public void Dispose() { try { if (this.Handle != IntPtr.Zero) this.DestroyHandle(); } catch { } }
    }

    private SystemEventWatcher themeWatcher;
    private EndSessionWatcher endWatcher;

    public TrayContext(bool debugMode, bool reviewOnly = false)
    {
        debug = debugMode;
        try { exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { exeIcon = SystemIcons.Application; }

        LoadAllIcons();
        LoadConfig();
        EnsureDefaultSlots();
        if (reviewOnly)
        {
            DetectLanguageIfNotSet();
            EnsurePlanList();
            activeGuid = GetActiveSchemeGuid();
            return;
        }
        EnsureBuiltInPowerSchemes();
        DetectLanguageIfNotSet();

        tray = new NotifyIcon();
        tray.Visible = false;
        tray.Text = L("Switch Power Plan", "Cambiar plan de energía");
        _trayMenu = BuildMenu();
        tray.MouseDown += OnTrayMouseDown;
        tray.MouseUp += OnTrayMouseUp;
        tray.MouseClick += OnTrayMouseClick;

        endWatcher = new EndSessionWatcher();
        themeWatcher = new SystemEventWatcher(
            () => { if (iconSetPref == IconSet.Auto) UpdateTrayIcon(); },
            QueueTrayRecovery,
            QueueScreenSaverSynchronization,
            HandleScreenSaverDisplayState,
            SuspendHoldPolling,
            QueueTrayRecovery
        );

        // Create an invisible dummy control to handle thread marshalling
        _syncControl = new Control();
        IntPtr forceHandle = _syncControl.Handle; // Force the OS handle to be created

        // Store the delegate in the class variable to prevent Garbage Collection
        _powerModeCallback = delegate (int mode, IntPtr ctx)
        {
            try
            {
                // Safely marshal the background notification to the main UI thread
                _syncControl.BeginInvoke(new Action(delegate ()
                {
                    string notifiedGuid = GetActiveSchemeGuid();
                    if (string.IsNullOrEmpty(notifiedGuid)) return;
                    bool planChanged = !string.Equals(activeGuid, notifiedGuid, StringComparison.OrdinalIgnoreCase);
                    if (_temporaryAlwaysOnActive && planChanged)
                        ClearTemporaryAlwaysOnState();
                    activeGuid = notifiedGuid;
                    RefreshPlansAndIcon();
                    HandleTvTransition(activeGuid);
                    if (planChanged) ApplyScreenSaverForPlan(activeGuid);
                    else QueueScreenSaverSynchronization();
                    QueueSpecialModeReconcile();
                }));
            }
            catch { }
        };

        // Register the safe callback
        PowerRegisterForEffectivePowerModeNotifications(1, _powerModeCallback, IntPtr.Zero, out powerNotifyHandle);

        for (int i = 0; i < 5; i++)
        {
            RefreshPlansAndIcon();
            if (!string.IsNullOrEmpty(activeGuid)) break;
            Thread.Sleep(250);
        }

        // Reconcile special Windows integrations in the background so startup
        // cannot be blocked by UAC, gpupdate, or CloudStore work.
        QueueSpecialModeReconcile();
        InitializeFeatureTimers();
        LoadSavedDisplaySnapshot();
        HandleTvTransition(activeGuid);
        ApplyScreenSaverForPlan(activeGuid);

        tray.Visible = true;
        QueueTrayRecovery(); // Verify registration after the message loop starts.

        SystemEvents.SessionEnding += (s, e) => { BeginShutdown("Context.SessionEnding"); };
        SystemEvents.SessionEnded += (s, e) => { BeginShutdown("Context.SessionEnded"); };
        Application.ApplicationExit += (s, e) => { BeginShutdown("Context.ApplicationExit"); };
    }

    private void EnsureDefaultSlots()
    {
        if (!slots.ContainsKey('A')) slots['A'] = new SlotConfig { Key = 'A' };
        if (!slots.ContainsKey('B')) slots['B'] = new SlotConfig { Key = 'B' };
        if (!slots.ContainsKey('C')) slots['C'] = new SlotConfig { Key = 'C' };
        if (!slots.ContainsKey('D')) slots['D'] = new SlotConfig { Key = 'D' };
        if (!slots.ContainsKey('E')) slots['E'] = new SlotConfig { Key = 'E' };
        if (!slots.ContainsKey('F')) slots['F'] = new SlotConfig { Key = 'F' };
    }


    private void EnsureBuiltInPowerSchemes()
    {
        try
        {
            // Balanced is the first template. If Windows' standard Balanced scheme
            // is missing, create a replacement Balanced scheme from any available
            // scheme and keep its generated/fixed GUID under our control.
            plans = ListPlans();
            string balancedGuid = EnsureManagedPlan(
                "Balanced",
                MANAGED_BALANCED,
                WINDOWS_BALANCED_TEMPLATE,
                "Balanced power plan managed by SwitchPowerTray.",
                null);

            if (string.IsNullOrEmpty(balancedGuid))
                return;

            // Create/locate the five companion modes. Existing plans with the
            // requested names are never reconfigured; only newly created plans
            // receive the layouts below.
            string alwaysOn = EnsureManagedPlan(
                "Always On",
                MANAGED_ALWAYS_ON,
                Guid.Parse(balancedGuid),
                "Keeps the computer and display on until the user changes power settings.",
                ConfigureAlwaysOnPlan);

            string dock = EnsureManagedPlan(
                "Desktop Docking Station",
                MANAGED_DESKTOP_DOCK,
                Guid.Parse(balancedGuid),
                "Docked desktop-style mode: closing the lid does not sleep or hibernate.",
                ConfigureDesktopDockPlan);

            string laptop = EnsureManagedPlan(
                "Laptop On The Go",
                MANAGED_LAPTOP,
                Guid.Parse(balancedGuid),
                "Portable laptop mode with hibernation-oriented lid and power behavior.",
                ConfigureLaptopPlan);

            string energy = EnsureManagedPlan(
                "Energy Saving",
                MANAGED_ENERGY_SAVING,
                Guid.Parse(balancedGuid),
                "Power-saving mode with shorter idle timers and energy saver behavior.",
                ConfigureEnergySavingPlan);

            string moon = EnsureManagedPlan(
                "Night",
                MANAGED_MOON,
                Guid.Parse(balancedGuid),
                "Night mode: turns off the display after 2.5 minutes of inactivity and enables Night light when supported.",
                ConfigureMoonPlan);

            _installedEnergyGuid = energy;
            _installedNightGuid = moon;
            AssignManagedSchemeToSlot('A', dock);
            AssignManagedSchemeToSlot('B', laptop);
            AssignManagedSchemeToSlot('C', alwaysOn);
            AssignManagedSchemeToSlot('D', moon);
            AssignManagedSchemeToSlot('E', balancedGuid);
            AssignManagedSchemeToSlot('F', energy);
            EnsureTvProfile(balancedGuid);

            SaveConfig();
            EnsurePlanList();
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  EnsureBuiltInPowerSchemes: " + ex + Environment.NewLine); } catch { }
        }
    }

    private delegate void NewPlanConfigurator(Guid scheme);

    private string EnsureManagedPlan(string desiredName, Guid managedGuid, Guid preferredTemplate,
                                     string description, NewPlanConfigurator configurator)
    {
        List<Plan> currentPlans = ListPlans();
        foreach (Plan p in currentPlans)
        {
            if (string.Equals(p.Name, desiredName, StringComparison.OrdinalIgnoreCase))
                return p.Guid;
        }

        Guid template = preferredTemplate;
        bool templateExists = false;
        foreach (Plan p in currentPlans)
        {
            if (string.Equals(p.Guid, template.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                templateExists = true;
                break;
            }
        }

        if (!templateExists)
        {
            // For Balanced only, the Windows standard GUID may be unavailable.
            // Fall back to the first scheme that exists.
            if (string.Equals(desiredName, "Balanced", StringComparison.OrdinalIgnoreCase) && currentPlans.Count > 0)
            {
                template = Guid.Parse(currentPlans[0].Guid);
                templateExists = true;
            }
        }

        if (!templateExists)
            return "";

        // If our managed GUID already exists, use it as-is. This is useful after
        // an interrupted startup where duplication completed but naming did not.
        foreach (Plan p in currentPlans)
        {
            if (string.Equals(p.Guid, managedGuid.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(p.Name, desiredName, StringComparison.Ordinal))
                    RunPowerCfg(new[] { "/changename", p.Guid, desiredName, description });
                return managedGuid.ToString();
            }
        }

        int rc = RunPowerCfg(new[] { "/duplicatescheme", template.ToString(), managedGuid.ToString() });
        if (rc != 0)
        {
            // Do not create a duplicate under an arbitrary GUID on failure.
            return "";
        }

        RunPowerCfg(new[] { "/changename", managedGuid.ToString(), desiredName, description });

        if (configurator != null)
            configurator(managedGuid);

        return managedGuid.ToString();
    }

    private int RunPowerCfg(string[] args)
    {
        try
        {
            string argText = "";
            foreach (string arg in args)
            {
                if (arg == null) continue;
                if (argText.Length > 0) argText += " ";
                argText += QuoteCommandArg(arg);
            }

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                Arguments = argText,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (Process p = Process.Start(psi))
            {
                if (p == null) return -1;
                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(6000))
                {
                    try { p.Kill(); } catch (InvalidOperationException) { }
                    LogSpecialIntegration("powercfg", "Timed out: " + argText);
                    return -1;
                }
                if (!Task.WaitAll(new Task[] { stdout, stderr }, 1000))
                {
                    LogSpecialIntegration("powercfg", "Output did not complete: " + argText);
                    return p.ExitCode;
                }
                string output = stdout.Result;
                string error = stderr.Result;
                if (p.ExitCode != 0)
                {
                    try
                    {
                        File.AppendAllText(
                            LogPath,
                            DateTime.Now.ToString("s") + "  powercfg " + argText +
                            " => " + p.ExitCode + "\r\n" +
                            output + "\r\n" + error + "\r\n");
                    }
                    catch { }
                }
                return p.ExitCode;
            }
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  powercfg exception: " + ex + Environment.NewLine); } catch { }
            return -1;
        }
    }

    private static string QuoteCommandArg(string s)
    {
        if (s == null) return "\"\"";
        if (s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return s;
        return "\"" + s.Replace("\"", "\\\"") + "\"";
    }

    private void ConfigureAlwaysOnPlan(Guid scheme)
    {
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, false, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, false, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, false, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, true, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, true, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, true, 0);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, false, 0);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, true, 0);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, false, 0);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, false, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, false, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, true, 0);
    }

    private void ConfigureDesktopDockPlan(Guid scheme)
    {
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, false, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, true, 0);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, false, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, true, 1);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, true, 15 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, false, 5 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, true, 15 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, false, 5 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, false, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, false, 0);
        SetPlanValue(scheme, SUB_DISK, SET_DISKIDLE, true, 30 * 60);
        SetPlanValue(scheme, SUB_DISK, SET_DISKIDLE, false, 30 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, false, 0);
    }

    private void ConfigureLaptopPlan(Guid scheme)
    {
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, false, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, true, 1);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, true, 5 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, false, 3 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, true, 60 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, false, 20 * 60);
    }

    private void ConfigureEnergySavingPlan(Guid scheme)
    {
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, false, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, true, 1);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, true, 5 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, false, 2 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, true, 2 * 60);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, false, 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, true, 15 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, false, 5 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, true, 60 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, false, 20 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, false, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_HYBRIDSLEEP, true, 1);
        SetPlanValue(scheme, SUB_SLEEP, SET_HYBRIDSLEEP, false, 1);
        SetPlanValue(scheme, SUB_DISK, SET_DISKIDLE, true, 10 * 60);
        SetPlanValue(scheme, SUB_DISK, SET_DISKIDLE, false, 5 * 60);
        SetPlanValue(scheme, SUB_ENERGYSAVER, SET_ESBRIGHTNESS, true, 50);
        SetPlanValue(scheme, SUB_ENERGYSAVER, SET_ESBRIGHTNESS, false, 50);
    }

    private void ConfigureMoonPlan(Guid scheme)
    {
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, false, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_LID, true, 2);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, false, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_PBUTTON, true, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, false, 1);
        SetPlanValue(scheme, SUB_BUTTONS, SET_SBUTTON, true, 1);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, true, 150);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, false, 150);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, true, 150);
        SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, false, 150);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, true, 5 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, false, 2 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, true, 30 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, false, 10 * 60);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, true, 0);
        SetPlanValue(scheme, SUB_SLEEP, SET_ALLOWWAKE, false, 0);
    }

    private static readonly Guid SUB_DISK = new Guid("0012ee47-9041-4b5d-9b77-535fba8b1442");
    private static readonly Guid SET_DISKIDLE = new Guid("6738e2c4-e8a5-4a42-b16a-e040e769756e");
    private static readonly Guid SET_HYBRIDSLEEP = new Guid("94ac6d29-73ce-41a6-809f-6363ba21b47e");
    private static readonly Guid SET_ALLOWWAKE = new Guid("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");
    private static readonly Guid SUB_ENERGYSAVER = new Guid("de830923-a562-41af-a086-e3a2c6bad2da");
    private static readonly Guid SET_ESBRIGHTNESS = new Guid("13d09884-f74e-474a-a852-b6bde8ad03a8");

    private void SetPlanValue(Guid scheme, Guid subgroup, Guid setting, bool ac, uint value)
    {
        try
        {
            Guid sub = subgroup, set = setting;
            uint rc = ac
                ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, value)
                : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, value);

            if (rc != 0)
            {
                try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  PowerWrite " + scheme + " " + setting + " " + (ac ? "AC" : "DC") + " = " + value + " => " + rc + Environment.NewLine); } catch { }
            }
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  SetPlanValue exception: " + ex + Environment.NewLine); } catch { }
        }
    }

    private void AssignManagedSchemeToSlot(char slotKey, string guid)
    {
        if (string.IsNullOrEmpty(guid)) return;

        if (explicitPlanSlots.Contains(slotKey)) return;
        SlotConfig existingSlot;
        if (slots.TryGetValue(slotKey, out existingSlot) && !string.IsNullOrEmpty(existingSlot.Guid))
        {
            foreach (Plan existingPlan in ListPlans())
                if (string.Equals(existingPlan.Guid, existingSlot.Guid, StringComparison.OrdinalIgnoreCase)) return;
        }

        // Never steal an existing plan assignment from another slot on startup.
        foreach (KeyValuePair<char, SlotConfig> kv in slots)
        {
            if (kv.Key == slotKey) continue;
            if (string.Equals(kv.Value.Guid, guid, StringComparison.OrdinalIgnoreCase))
                return;
        }

        if (!slots.ContainsKey(slotKey))
            slots[slotKey] = new SlotConfig { Key = slotKey };

        slots[slotKey].Guid = guid;
    }

    private void DetectLanguageIfNotSet()
    {
        if (languageLoadedFromConfig) return;
        try
        {
            string ui = CultureInfo.InstalledUICulture.TwoLetterISOLanguageName;
            uiLanguage = string.Equals(ui, "es", StringComparison.OrdinalIgnoreCase) ? UiLanguage.Spanish : UiLanguage.English;
        }
        catch { uiLanguage = UiLanguage.English; }
    }

    internal static void BeginShutdown(string src)
    {
        _blockLaunch = true;
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  BeginShutdown: " + src + Environment.NewLine); } catch { }
    }

    // ---------- Event handlers ----------
    private void OnTrayMouseClick(object sender, MouseEventArgs e)
    {
        if (_polledHoldActive && _heldButton == e.Button) FinishPolledHold();
        if (_suppressTrayClick) { _suppressTrayClick = false; return; }
        if (e.Button == MouseButtons.Right)
        {
            SetForegroundWindow(_trayMenuHost.Handle);
            _trayMenu.Show(Cursor.Position);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            if (!_temporaryAlwaysOnActive) ToggleToNextAssigned();
        }
    }

    private bool IsPlanAssignedToAnotherSlot(char currentSlotKey, string guid)
    {
        if (string.IsNullOrEmpty(guid)) return false;

        foreach (KeyValuePair<char, SlotConfig> kv in slots)
        {
            if (kv.Key == currentSlotKey) continue;
            if (!string.IsNullOrEmpty(kv.Value.Guid) &&
                string.Equals(kv.Value.Guid, guid, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private void OnAssignClickDynamic(object sender, EventArgs e)
    {
        ToolStripMenuItem mi = sender as ToolStripMenuItem;
        if (mi == null || mi.Tag == null) return;
        AssignTagDynamic t = (AssignTagDynamic)mi.Tag;

        EnsureDefaultSlots();
        if (!slots.ContainsKey(t.SlotKey)) slots[t.SlotKey] = new SlotConfig { Key = t.SlotKey };

        if (IsPlanAssignedToAnotherSlot(t.SlotKey, t.Guid))
            return;

        slots[t.SlotKey].Guid = t.Guid ?? "";
        SaveConfig();
        UpdateTrayIcon();
    }

    private void OnSwitchToClick(object sender, EventArgs e)
    {
        ToolStripMenuItem mi = sender as ToolStripMenuItem;
        if (mi == null || mi.Tag == null) return;
        string guid = mi.Tag as string;
        if (!string.IsNullOrEmpty(guid) && !TrySetActive(guid))
            ShowChangeError(L("Windows did not switch to this power plan.",
                "Windows no cambi\u00f3 a este plan de energ\u00eda."));
    }

    private void OnThemeAuto(object sender, EventArgs e) { iconSetPref = IconSet.Auto; SaveConfig(); UpdateTrayIcon(); }
    private void OnThemeLight(object sender, EventArgs e) { iconSetPref = IconSet.Light; SaveConfig(); UpdateTrayIcon(); }
    private void OnThemeDark(object sender, EventArgs e) { iconSetPref = IconSet.Dark; SaveConfig(); UpdateTrayIcon(); }

    private void OnLanguageEnglish(object sender, EventArgs e) { uiLanguage = UiLanguage.English; SaveConfig(); CloseContextMenu(); RebuildMenu(); }
    private void OnLanguageSpanish(object sender, EventArgs e) { uiLanguage = UiLanguage.Spanish; SaveConfig(); CloseContextMenu(); RebuildMenu(); }

    private void RebuildMenu()
    {
        if (tray == null) return;
        ContextMenuStrip oldMenu = _trayMenu;
        _trayMenu = BuildMenu();
        if (oldMenu != null) oldMenu.Dispose();
        tray.Text = L("Switch Power Plan", "Cambiar plan de energía");
    }

    private void OnOpenPowerOptions(object sender, EventArgs e) { try { Process.Start("control.exe", "powercfg.cpl"); } catch { } }

    private void OnExit(object sender, EventArgs e) { ExitThread(); }

    private void WireNoCloseOnItemClick(ToolStripDropDown drop)
    {
        // Kept for source compatibility only.
        // The old Closing handler made WinForms menus stay open when the user
        // clicked outside them. Normal WinForms closing behavior is intentional.
    }

    private void CloseContextMenu()
    {
        try
        {
            if (_openContextMenu != null && !_openContextMenu.IsDisposed)
                _openContextMenu.Close(ToolStripDropDownCloseReason.Keyboard);
        }
        catch { }
    }

    private void OnContextMenuOpening(object sender, CancelEventArgs e)
    {
        _openContextMenu = sender as ContextMenuStrip;
    }

    private void OnContextMenuClosed(object sender, ToolStripDropDownClosedEventArgs e)
    {
        if (ReferenceEquals(_openContextMenu, sender))
            _openContextMenu = null;
    }

    private bool IsStandardSlot(char slotKey) { return (slotKey >= 'A' && slotKey <= 'F') || (_tvSlot != '\0' && slotKey == _tvSlot); }

    private string GetStandardIconName(char slotKey)
    {
        if (_tvSlot != '\0' && slotKey == _tvSlot) return L("TV / Beamer Icon", "Icono TV / Proyector");
        switch (slotKey)
        {
            case 'A': return L("Desktop Icon", "Icono de escritorio");
            case 'B': return L("Laptop Icon", "Icono de laptop");
            case 'C': return L("Bolt Icon", "Icono de rayo");
            case 'D': return L("Night Icon", "Icono de noche");
            case 'E': return L("Balanced Icon", "Icono de equilibrado");
            case 'F': return L("Energy Saving Icon", "Icono de ahorro de energía");
            default: return "";
        }
    }

    private string SlotMenuTitle(char slotKey)
    {
        if (IsStandardSlot(slotKey)) return L("Assign Slot " + slotKey + " (" + GetStandardIconName(slotKey) + ")", "Asignar ranura " + slotKey + " (" + GetStandardIconName(slotKey) + ")");
        return L("Assign Slot " + slotKey + "", "Asignar ranura " + slotKey + "");
    }

    // ---------- Menu construction ----------
    private ContextMenuStrip BuildMenu()
    {
        EnsureDefaultSlots();
        var menu = new ContextMenuStrip();

        var statusItem = new ToolStripMenuItem { Name = "CurrentPlan", Enabled = false };
        menu.Items.Add(statusItem);
        menu.Items.Add(BuildAdvancedSettingsMenu());
        menu.Items.Add(BuildSwitchToSubmenu());
        var temporaryAlwaysOnItem = new ToolStripMenuItem(L("Keep awake temporarily", "Mantener despierto temporalmente"));
        var quickItem = new ToolStripMenuItem(L("For a set time...", "Durante un tiempo..."), null, delegate { CloseContextMenu(); ShowQuickTemporaryDialog(); });
        var advancedItem = new ToolStripMenuItem(L("Until a task finishes...", "Hasta que termine una tarea..."), null, delegate { CloseContextMenu(); ShowTemporaryAlwaysOnDialog(); });
        var stopItem = new ToolStripMenuItem(L("Stop session (keep current plan)", "Detener sesi\u00f3n (mantener plan actual)"), null, delegate { OnTemporaryAlwaysOnMenuClick(); });
        temporaryAlwaysOnItem.DropDownItems.Add(quickItem);
        temporaryAlwaysOnItem.DropDownItems.Add(advancedItem);
        temporaryAlwaysOnItem.DropDownItems.Add(stopItem);
        menu.Opening += delegate
        {
            string current = GetActiveSchemeGuid();
            string name = IsListedPlan(current) ? FindPlanName(current) : ReadPlanDisplayName(current);
            statusItem.Text = L("Active plan: ", "Plan activo: ") + name
                + (_temporaryAlwaysOnActive ? L("  |  Keep-awake active", "  |  Sesi\u00f3n temporal activa") : "");
            quickItem.Visible = advancedItem.Visible = !_temporaryAlwaysOnActive;
            quickItem.Enabled = advancedItem.Enabled = !_temporaryAlwaysOnActive;
            stopItem.Visible = _temporaryAlwaysOnActive;
            temporaryAlwaysOnItem.Text = _temporaryAlwaysOnActive && _temporaryTrigger == TemporaryAlwaysOnTrigger.DataActivity
                ? TransferPhaseText() : L("Keep awake temporarily", "Mantener despierto temporalmente");
            temporaryAlwaysOnItem.Checked = _temporaryAlwaysOnActive;
        };
        menu.Items.Add(temporaryAlwaysOnItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem(L("Exit", "Salir"), null, OnExit));

        menu.Opening += OnContextMenuOpening;
        menu.Closed += OnContextMenuClosed;
        return menu;
    }

    private ToolStripMenuItem BuildAdvancedSettingsMenu()
    {
        var root = new ToolStripMenuItem(L("Settings", "Configuraci\u00f3n"));
        root.DropDownOpening += delegate
        {
            DisposeMenuItems(root);
            var cycle = new ToolStripMenuItem(L("Plan cycle and shortcuts", "Ciclo de planes y atajos"));
            cycle.DropDownItems.Add(new ToolStripMenuItem(L("Edit plans, order and icons...", "Editar planes, orden e iconos..."), null,
                delegate { CloseContextMenu(); ShowPlanEditor(); }));
            cycle.DropDownItems.Add(new ToolStripMenuItem(L("Long-click shortcuts...", "Atajos de clic largo..."), null, delegate { CloseContextMenu(); ShowHoldSettingsDialog(); }));
            cycle.DropDownItems.Add(new ToolStripMenuItem(L("Switch to next plan", "Cambiar al siguiente plan"), null, OnToggleNow));

            var power = BuildPowerSettingsWindowItem();

            var screen = new ToolStripMenuItem(L("Screen saver and projection", "Protector de pantalla y proyecci\u00f3n"));
            screen.DropDownItems.Add(BuildScreenSaverMenu());
            screen.DropDownItems.Add(BuildTvSettingsMenu());

            var app = new ToolStripMenuItem(L("App preferences", "Preferencias de la app"));
            app.DropDownItems.Add(BuildStartupMenuItem());

            app.DropDownItems.Add(BuildThemeMenu());
            app.DropDownItems.Add(BuildLanguageMenu());
            root.DropDownItems.AddRange(new ToolStripItem[] { cycle, power, screen, app });
        };
        return root;
    }

    private string ReadPlanDisplayName(string guid)
    {
        Guid g;
        if (!Guid.TryParse(guid, out g)) return L("Unavailable", "No disponible");
        return ReadFriendlyName(g) ?? L("Unknown plan", "Plan desconocido");
    }

    private ToolStripMenuItem BuildLanguageMenu()
    {
        var sub = new ToolStripMenuItem(L("Language", "Idioma"));
        sub.DropDownOpening += delegate
        {
            DisposeMenuItems(sub);
            var enItem = new ToolStripMenuItem("English", null, OnLanguageEnglish) { Checked = (uiLanguage == UiLanguage.English) };
            var esItem = new ToolStripMenuItem("Español", null, OnLanguageSpanish) { Checked = (uiLanguage == UiLanguage.Spanish) };
            sub.DropDownItems.Add(enItem);
            sub.DropDownItems.Add(esItem);
        };
        WireNoCloseOnItemClick(sub.DropDown);
        return sub;
    }

    private void OnToggleNow(object sender, EventArgs e) { ToggleToNextAssigned(); }

    private void OnTemporaryAlwaysOnMenuClick()
    {
        CloseContextMenu();
        if (_temporaryAlwaysOnActive)
        {
            ClearTemporaryAlwaysOnState();
            return;
        }
        ShowTemporaryAlwaysOnDialog();
    }

    private string FormatTransferRate(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024 * 1024.0)
            return (bytesPerSecond / (1024 * 1024 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " GB/s";
        if (bytesPerSecond >= 1024 * 1024.0)
            return (bytesPerSecond / (1024 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " MB/s";
        if (bytesPerSecond >= 1024.0)
            return (bytesPerSecond / 1024.0).ToString("0.0", CultureInfo.CurrentCulture) + " KB/s";
        return bytesPerSecond.ToString("0", CultureInfo.CurrentCulture) + " B/s";
    }

    private void ShowTemporaryAlwaysOnDialog(Action<Form> inspect = null)
    {
        if (_temporaryAlwaysOnActive) return;
        if (inspect == null) CheckScreenSaverDisplayOffWake();
        EnsureDefaultSlots();
        EnsurePlanList();
        string screenSaverBaseGuid = GetActiveSchemeGuid();

        var returnItems = new List<Tuple<char, string, string>>();
        foreach (KeyValuePair<char, SlotConfig> kv in slots)
        {
            if (string.IsNullOrEmpty(kv.Value.Guid)) continue;
            if (IsListedPlan(kv.Value.Guid))
                returnItems.Add(Tuple.Create(kv.Key, kv.Value.Guid, FindPlanName(kv.Value.Guid) + " (" + kv.Key + ")"));
        }

        using (Form f = new Form
        {
            Text = L("Temporary Always On", "Siempre encendido temporal"),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(720, 625)
        })
        {
            Label intro = new Label
            {
                Left = 14, Top = 14, Width = 670, Height = 54,
                Text = L(
                    "Keep the device awake while a window, process or data activity is running, without changing your power plan, brightness, Night light or Energy Saver. When the trigger ends, perform the selected end action.",
                    "Mantén el equipo despierto mientras una ventana, proceso o actividad siga activa, sin cambiar el plan, brillo, Luz nocturna o Ahorro de energía. Al terminar se realiza la acción seleccionada."),
                AutoSize = false
            };
            f.Controls.Add(intro);

            Panel triggerModePanel = new Panel
            {
                Left = 12, Top = 76, Width = 670, Height = 32
            };
            RadioButton windowRadio = new RadioButton
            {
                Name = "TemporaryWindowTrigger",
                Left = 6, Top = 3, Width = 210,
                Text = L("Selected window", "Ventana seleccionada"),
                Checked = true
            };
            RadioButton processRadio = new RadioButton
            {
                Name = "TemporaryProcessTrigger",
                Left = 223, Top = 3, Width = 235,
                Text = L("Running task / process", "Tarea / proceso en ejecución")
            };
            RadioButton activityRadio = new RadioButton
            {
                Name = "TemporaryActivityTrigger",
                Left = 466, Top = 3, Width = 200,
                Text = L("Data transfer / activity", "Transferencia / actividad")
            };
            triggerModePanel.Controls.Add(windowRadio);
            triggerModePanel.Controls.Add(processRadio);
            triggerModePanel.Controls.Add(activityRadio);
            f.Controls.Add(triggerModePanel);

            ComboBox windowCombo = new ComboBox
            {
                Left = 18, Top = 112, Width = 380, Height = 26,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            ComboBox processCombo = new ComboBox
            {
                Left = 18, Top = 112, Width = 380, Height = 26,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Visible = false
            };
            ComboBox activityCombo = new ComboBox
            {
                Left = 18, Top = 112, Width = 380, Height = 26,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Visible = false
            };
            activityCombo.DropDownWidth = 980;
            ToolTip activityItemToolTip = new ToolTip
            {
                AutoPopDelay = 12000,
                InitialDelay = 250,
                ReshowDelay = 100,
                ShowAlways = true
            };
            System.Windows.Forms.Timer activityComboHoverTimer = new System.Windows.Forms.Timer { Interval = 80 };
            int activityComboHoverIndex = -1;
            activityCombo.DropDown += delegate
            {
                activityComboHoverIndex = -1;
                activityComboHoverTimer.Start();
            };
            activityCombo.DropDownClosed += delegate
            {
                activityComboHoverTimer.Stop();
                activityItemToolTip.Hide(activityCombo);
                activityComboHoverIndex = -1;
            };
            activityComboHoverTimer.Tick += delegate
            {
                UpdateActivityComboHoverTooltip(activityCombo, activityItemToolTip, ref activityComboHoverIndex);
            };
            Button refreshTargets = new Button
            {
                Left = 408, Top = 111, Width = 82, Height = 28,
                Text = L("Refresh", "Actualizar")
            };
            Button processSnapshotButton = new Button
            {
                Left = 498, Top = 111, Width = 92, Height = 28,
                Text = L("Capture new...", "Capturar..."),
                Visible = false
            };
            Button activitySnapshotButton = new Button
            {
                Left = 498, Top = 111, Width = 92, Height = 28,
                Text = L("Capture new...", "Capturar..."),
                Visible = false
            };
            f.Controls.Add(windowCombo); f.Controls.Add(processCombo); f.Controls.Add(activityCombo); f.Controls.Add(refreshTargets); f.Controls.Add(processSnapshotButton); f.Controls.Add(activitySnapshotButton);

            Label snapshotStatus = new Label
            {
                Left = 18, Top = 145, Width = 670, Height = 32,
                Text = "",
                AutoSize = false,
                Visible = false
            };
            f.Controls.Add(snapshotStatus);

            Label snapshotEndModeLabel = new Label
            {
                Left = 18, Top = 184, Width = 165, Height = 22,
                Text = L("End trigger when:", "Finalizar activador cuando:"),
                Visible = false
            };
            f.Controls.Add(snapshotEndModeLabel);

            ComboBox snapshotEndModeCombo = new ComboBox
            {
                Left = 190, Top = 181, Width = 468, Height = 28,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Visible = false
            };
            snapshotEndModeCombo.Items.Add(L("When selected process ends", "Cuando termine el proceso seleccionado"));
            snapshotEndModeCombo.Items.Add(L("When selected executable family ends", "Cuando termine la familia del ejecutable seleccionado"));
            snapshotEndModeCombo.Items.Add(L("When all snapshotted processes end", "Cuando terminen todos los procesos capturados"));
            snapshotEndModeCombo.Items.Add(L("When executable family AND all snapshotted processes end", "Cuando termine la familia del ejecutable Y todos los procesos capturados"));
            snapshotEndModeCombo.SelectedIndex = 0;
            f.Controls.Add(snapshotEndModeCombo);

            Label activityEndModeLabel = new Label
            {
                Left = 18, Top = 184, Width = 165, Height = 22,
                Text = L("End trigger when:", "Finalizar activador cuando:"),
                Visible = false
            };
            f.Controls.Add(activityEndModeLabel);

            ComboBox activityEndModeCombo = new ComboBox
            {
                Left = 190, Top = 181, Width = 468, Height = 28,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Visible = false
            };
            activityEndModeCombo.Items.Add(L("When selected data transfer ends", "Cuando termine la transferencia de datos seleccionada"));
            activityEndModeCombo.Items.Add(L("When selected data transfer activity family ends", "Cuando termine la familia de actividad de transferencia seleccionada"));
            activityEndModeCombo.Items.Add(L("When all snapshotted data transfers end", "Cuando terminen todas las transferencias de datos capturadas"));
            activityEndModeCombo.SelectedIndex = 0;
            f.Controls.Add(activityEndModeCombo);

            Label activityTargetLabel = new Label
            {
                Left = 18, Top = 145, Width = 160, Height = 22,
                Text = L("Detected transfer/activity:", "Transferencia / actividad detectada:"),
                Visible = false
            };
            f.Controls.Add(activityTargetLabel);

            CheckBox activityShowSource = new CheckBox
            {
                Left = 18, Top = 181, Width = 260, Height = 22,
                Text = L("Show source / remote context", "Mostrar contexto de origen / remoto"),
                Visible = false
            };
            CheckBox activityShowDestination = new CheckBox
            {
                Left = 285, Top = 181, Width = 275, Height = 22,
                Text = L("Show destination / local context", "Mostrar contexto de destino / local"),
                Visible = false
            };
            f.Controls.Add(activityShowSource);
            f.Controls.Add(activityShowDestination);

            Label dataInfo = new Label
            {
                Left = 18, Top = 207, Width = 670, Height = 42,
                Text = L(
                    "Start a download, upload, copy, extraction, or other sustained data-transfer activity. Optional source/destination context can make similar transfers easier to distinguish. Exact website URLs and arbitrary file paths are not universally exposed by generic Windows per-process I/O counters.",
                    "Inicia una descarga, subida, copia, extracción u otra actividad sostenida de transferencia. El contexto opcional de origen/destino ayuda a distinguir transferencias similares. Windows no expone universalmente las URL exactas ni las rutas de archivo mediante contadores genéricos de E/S por proceso."),
                AutoSize = false,
                Visible = false
            };
            f.Controls.Add(dataInfo);

            Label targetHint = new Label
            {
                Left = 18, Top = 180, Width = 670, Height = 38,
                Text = L("The selected window/process must be running when you start the temporary mode.", "La ventana/proceso seleccionado debe estar ejecutándose al iniciar el modo temporal."),
                AutoSize = false
            };
            f.Controls.Add(targetHint);

            Label endActionLabel = new Label
            {
                Left = 18, Top = 225, Width = 260, Height = 22,
                Text = L("When it ends:", "Cuando termine:")
            };
            f.Controls.Add(endActionLabel);

            ComboBox endActionCombo = new ComboBox
            {
                Left = 18, Top = 250, Width = 390, Height = 27,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            endActionCombo.Items.Add(L("Return to selected slot", "Volver a la ranura seleccionada"));
            endActionCombo.Items.Add(L("Lock", "Bloquear"));
            endActionCombo.Items.Add(L("Sleep", "Suspender"));
            endActionCombo.Items.Add(L("Hibernate", "Hibernar"));
            endActionCombo.Items.Add(L("Shut down", "Apagar"));
            endActionCombo.Items.Add(L("Restart", "Reiniciar"));
            endActionCombo.Items.Add(L("Nothing", "Nada"));
            endActionCombo.SelectedIndex = (int)TemporaryEndAction.Nothing;
            f.Controls.Add(endActionCombo);

            Label returnLabel = new Label
            {
                Left = 18, Top = 284, Width = 300, Height = 22,
                Text = L("Return to slot:", "Volver a la ranura:")
            };
            f.Controls.Add(returnLabel);

            ComboBox returnCombo = new ComboBox
            {
                Left = 18, Top = 309, Width = 390, Height = 27,
                DropDownStyle = ComboBoxStyle.DropDownList,
                DisplayMember = "Item3"
            };
            foreach (Tuple<char, string, string> item in returnItems) returnCombo.Items.Add(item);
            int defaultReturn = 0;
            for (int i = 0; i < returnItems.Count; i++)
            {
                if (string.Equals(returnItems[i].Item2, activeGuid, StringComparison.OrdinalIgnoreCase)) { defaultReturn = i; break; }
            }
            if (returnItems.Count > 0) returnCombo.SelectedIndex = defaultReturn;
            f.Controls.Add(returnCombo);

            CheckBox displayOffCheck = new CheckBox
            {
                Name = "AdvancedDisplayOff",
                Left = 18, Top = 345, Width = 430, Height = 22,
                Text = L("Turn display off during Temporary Always On session", "Apagar la pantalla durante la sesión de Siempre encendido temporal")
            };
            f.Controls.Add(displayOffCheck);

            Panel displayOffModePanel = new Panel
            {
                Left = 30, Top = 366, Width = 510, Height = 32
            };
            RadioButton displayOffImmediately = new RadioButton
            {
                Name = "AdvancedDisplayImmediately",
                Left = 6, Top = 3, Width = 205, Height = 22,
                Text = L("Immediately after Start", "Inmediatamente al iniciar"),
                Checked = true,
                Enabled = false
            };
            RadioButton displayOffAfter = new RadioButton
            {
                Name = "AdvancedDisplayAfter",
                Left = 215, Top = 3, Width = 145, Height = 22,
                Text = L("After", "Después de"),
                Enabled = false
            };
            NumericUpDown displayOffMinutes = new NumericUpDown
            {
                Name = "AdvancedDisplayMinutes",
                Left = 362, Top = 1, Width = 60, Height = 24,
                Minimum = 1, Maximum = 999, Value = 5,
                Enabled = false
            };
            Label displayOffMinutesLabel = new Label
            {
                Left = 427, Top = 4, Width = 75, Height = 20,
                Text = L("min", "min"),
                Enabled = false
            };
            displayOffModePanel.Controls.Add(displayOffImmediately);
            displayOffModePanel.Controls.Add(displayOffAfter);
            displayOffModePanel.Controls.Add(displayOffMinutes);
            displayOffModePanel.Controls.Add(displayOffMinutesLabel);
            f.Controls.Add(displayOffModePanel);

            Action syncDisplayOffControls = delegate
            {
                bool enabled = displayOffCheck.Checked;
                displayOffImmediately.Enabled = enabled;
                displayOffAfter.Enabled = enabled;
                displayOffMinutes.Enabled = enabled && displayOffAfter.Checked;
                displayOffMinutesLabel.Enabled = enabled && displayOffAfter.Checked;
            };
            displayOffCheck.CheckedChanged += delegate { syncDisplayOffControls(); };
            displayOffImmediately.CheckedChanged += delegate { syncDisplayOffControls(); };
            displayOffAfter.CheckedChanged += delegate { syncDisplayOffControls(); };
            syncDisplayOffControls();

            var screenSaverCheck = CreateTemporarySaverChoice("AdvancedScreenSaverEnabled");
            screenSaverCheck.SetBounds(16, 216, 478, 26);
            var screenSaverImmediately = new CheckBox { Name = "AdvancedScreenSaverImmediately", Left = 36, Width = 640, Height = 24,
                Text = L("Start screen saver immediately", "Iniciar el protector de pantalla inmediatamente") };
            var screenSaverHint = new Label { Left = 18, Width = 660, Height = 40,
                Text = L("Uses the profile's saver. Immediate saver and immediate display-off exclude each other. Saver first, then delayed display-off is allowed.",
                         "Usa el protector del perfil. El inicio inmediato excluye el apagado inmediato. Puedes iniciar el protector y apagar la pantalla después.") };
            f.Controls.Add(screenSaverCheck); f.Controls.Add(screenSaverImmediately); f.Controls.Add(screenSaverHint);
            WireTemporaryStartOptions(screenSaverCheck, screenSaverImmediately, displayOffCheck, displayOffImmediately);

            Button ok = new Button
            {
                Text = L("Start", "Iniciar"),
                Left = 510, Top = 430, Width = 80, Height = 30,
                DialogResult = DialogResult.None
            };
            Button cancel = new Button
            {
                Text = L("Cancel", "Cancelar"),
                Left = 600, Top = 430, Width = 80, Height = 30,
                DialogResult = DialogResult.Cancel
            };
            f.Controls.Add(ok); f.Controls.Add(cancel);
            f.AcceptButton = ok; f.CancelButton = cancel;

            bool processSnapshotActive = false;
            HashSet<int> snapshotBaseline = new HashSet<int>();
            Dictionary<int, ProcessTarget> snapshotProcesses = new Dictionary<int, ProcessTarget>();
            System.Windows.Forms.Timer captureTimer = null;
            Form captureForm = null;
            System.Windows.Forms.Timer activityListTimer = null;
            Dictionary<int, ProcessIoSnapshot> activityListPreviousIo = new Dictionary<int, ProcessIoSnapshot>();
            Dictionary<int, DataActivityTarget> activityCandidates = new Dictionary<int, DataActivityTarget>();
            DateTime activityListLastSampleUtc = DateTime.MinValue;

            // Optional Data transfer/activity snapshot. Unlike the live activity list,
            // the snapshot establishes an I/O baseline first and then records processes
            // that actually show transfer activity during the capture window.
            bool dataActivitySnapshotActive = false;
            HashSet<int> dataActivitySnapshotBaselinePids = new HashSet<int>();
            Dictionary<int, ProcessIoSnapshot> dataActivitySnapshotBaselineIo = new Dictionary<int, ProcessIoSnapshot>();
            Dictionary<int, ProcessIoSnapshot> dataActivitySnapshotPreviousIo = new Dictionary<int, ProcessIoSnapshot>();
            Dictionary<int, DataActivityTarget> dataActivitySnapshotCandidates = new Dictionary<int, DataActivityTarget>();
            DateTime dataActivitySnapshotLastSampleUtc = DateTime.MinValue;

            Action populateDataActivityCandidates = delegate
            {
                int selectedPid = 0;
                DataActivityTarget selected = activityCombo.SelectedItem as DataActivityTarget;
                if (selected != null) selectedPid = selected.ProcessId;

                DateTime now = DateTime.UtcNow;
                if (activityListLastSampleUtc == DateTime.MinValue)
                    activityListLastSampleUtc = now;
                double elapsed = (now - activityListLastSampleUtc).TotalSeconds;
                if (elapsed <= 0.05) elapsed = 1.0;
                activityListLastSampleUtc = now;

                HashSet<int> currentPids = GetCurrentProcessIds();
                foreach (int pid in currentPids)
                {
                    ProcessIoSnapshot current;
                    if (!TryGetProcessIoSnapshot(pid, out current)) continue;

                    ProcessIoSnapshot previous;
                    if (activityListPreviousIo.TryGetValue(pid, out previous))
                    {
                        ulong deltaRead = current.ReadTransferCount >= previous.ReadTransferCount
                            ? current.ReadTransferCount - previous.ReadTransferCount : 0;
                        ulong deltaWrite = current.WriteTransferCount >= previous.WriteTransferCount
                            ? current.WriteTransferCount - previous.WriteTransferCount : 0;
                        double readRate = (double)deltaRead / elapsed;
                        double writeRate = (double)deltaWrite / elapsed;
                        double totalRate = readRate + writeRate;

                        if (totalRate >= 8 * 1024)
                        {
                            ProcessTarget pt = GetProcessTargetById(pid);
                            string name = pt != null && !string.IsNullOrEmpty(pt.ProcessName) ? pt.ProcessName : "Process";
                            string direction;
                            if (readRate > writeRate * 1.75)
                                direction = L("Read activity", "Actividad de lectura");
                            else if (writeRate > readRate * 1.75)
                                direction = L("Write activity", "Actividad de escritura");
                            else
                                direction = L("Read + write activity", "Actividad de lectura + escritura");

                            string rateText = FormatTransferRate(totalRate);
                            string classification = BuildDataActivityClassification(pid, readRate, writeRate);
string sourceContext = activityShowSource.Checked ? GetDataActivitySourceContext(pid) : "";
                            string destinationContext = activityShowDestination.Checked ? GetDataActivityDestinationContext(pid) : "";
                            string display = name + " (PID " + pid.ToString(CultureInfo.InvariantCulture) + ") — " + direction + " — " + rateText;
                             if (!string.IsNullOrEmpty(classification)) display += " — " + classification;
                            if (!string.IsNullOrEmpty(sourceContext)) display += " — " + sourceContext;
                            if (!string.IsNullOrEmpty(destinationContext)) display += " — " + destinationContext;
                            activityCandidates[pid] = new DataActivityTarget
                            {
                                ProcessId = pid,
                                ProcessName = name,
                                ReadBytesPerSecond = readRate,
                                WriteBytesPerSecond = writeRate,
                                LastSeenUtc = now,
                                SourceContext = sourceContext,
                                DestinationContext = destinationContext,
                                Display = display
                            };
                        }
                    }

                    activityListPreviousIo[pid] = current;
                }

                var stale = new List<int>();
                foreach (KeyValuePair<int, DataActivityTarget> kv in activityCandidates)
                    if ((now - kv.Value.LastSeenUtc).TotalSeconds > 10) stale.Add(kv.Key);
                foreach (int pid in stale) activityCandidates.Remove(pid);

                foreach (KeyValuePair<int, ProcessIoSnapshot> kv in new List<KeyValuePair<int, ProcessIoSnapshot>>(activityListPreviousIo))
                    if (!currentPids.Contains(kv.Key)) activityListPreviousIo.Remove(kv.Key);

                activityCombo.Items.Clear();
                var list = new List<DataActivityTarget>(activityCandidates.Values);
                list.Sort(delegate (DataActivityTarget a, DataActivityTarget b)
                {
                    int c = b.ReadBytesPerSecond.CompareTo(a.ReadBytesPerSecond);
                    if (c == 0) c = b.WriteBytesPerSecond.CompareTo(a.WriteBytesPerSecond);
                    if (c == 0) c = string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase);
                    return c;
                });
                foreach (DataActivityTarget target in list) activityCombo.Items.Add(target);

                if (selectedPid != 0)
                {
                    for (int i = 0; i < activityCombo.Items.Count; i++)
                    {
                        DataActivityTarget target = activityCombo.Items[i] as DataActivityTarget;
                        if (target != null && target.ProcessId == selectedPid)
                        {
                            activityCombo.SelectedIndex = i;
                            break;
                        }
                    }
                }
                if (activityCombo.SelectedIndex < 0) activityCombo.SelectedIndex = -1;
            };

            Action beginActivityListMonitoring = delegate
            {
                if (activityListTimer != null) return;
                activityListPreviousIo.Clear();
                activityCandidates.Clear();
                activityListLastSampleUtc = DateTime.MinValue;
                populateDataActivityCandidates();
                activityListTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                activityListTimer.Tick += delegate { populateDataActivityCandidates(); };
                activityListTimer.Start();
            };

            Action stopActivityListMonitoring = delegate
            {
                if (activityListTimer != null)
                {
                    activityListTimer.Stop();
                    activityListTimer.Dispose();
                    activityListTimer = null;
                }
                activityListPreviousIo.Clear();
                activityCandidates.Clear();
                activityListLastSampleUtc = DateTime.MinValue;
            };

            Action populateDataActivitySnapshotResults = delegate
            {
                int selectedPid = 0;
                DataActivityTarget selected = activityCombo.SelectedItem as DataActivityTarget;
                if (selected != null) selectedPid = selected.ProcessId;
                activityCombo.Items.Clear();

                var list = new List<DataActivityTarget>(dataActivitySnapshotCandidates.Values);
                list.Sort(delegate (DataActivityTarget a, DataActivityTarget b)
                {
                    double ar = Math.Max(a.ReadBytesPerSecond, a.WriteBytesPerSecond);
                    double br = Math.Max(b.ReadBytesPerSecond, b.WriteBytesPerSecond);
                    int c = br.CompareTo(ar);
                    if (c == 0) c = string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase);
                    return c;
                });
                foreach (DataActivityTarget target in list) activityCombo.Items.Add(target);

                if (selectedPid != 0)
                {
                    for (int i = 0; i < activityCombo.Items.Count; i++)
                    {
                        DataActivityTarget target = activityCombo.Items[i] as DataActivityTarget;
                        if (target != null && target.ProcessId == selectedPid)
                        {
                            activityCombo.SelectedIndex = i;
                            break;
                        }
                    }
                }
                if (activityCombo.SelectedIndex < 0 && activityCombo.Items.Count > 0)
                    activityCombo.SelectedIndex = 0;
            };

            Action clearDataActivitySnapshot = delegate
            {
                dataActivitySnapshotActive = false;
                dataActivitySnapshotBaselinePids.Clear();
                dataActivitySnapshotBaselineIo.Clear();
                dataActivitySnapshotPreviousIo.Clear();
                dataActivitySnapshotCandidates.Clear();
                dataActivitySnapshotLastSampleUtc = DateTime.MinValue;
            };

            Action beginDataActivitySnapshotCapture = delegate
            {
                dataActivitySnapshotBaselinePids = GetCurrentProcessIds();
                dataActivitySnapshotBaselineIo.Clear();
                dataActivitySnapshotPreviousIo.Clear();
                dataActivitySnapshotCandidates.Clear();
                dataActivitySnapshotLastSampleUtc = DateTime.UtcNow;
                dataActivitySnapshotActive = true;
                activityCombo.Items.Clear();
                ok.Enabled = false;

                if (captureForm == null) return;

                captureForm.Text = L("Data transfer snapshot", "Captura de transferencia de datos");
                Label captureLabel = null;
                Label countLabel = null;
                foreach (Control c in captureForm.Controls)
                {
                    if (c is Label && c.Tag as string == "capture") captureLabel = c as Label;
                    else if (c is Label && c.Tag as string == "count") countLabel = c as Label;
                }

                foreach (int pid in dataActivitySnapshotBaselinePids)
                {
                    ProcessIoSnapshot baseline;
                    if (TryGetProcessIoSnapshot(pid, out baseline))
                    {
                        dataActivitySnapshotBaselineIo[pid] = baseline;
                        dataActivitySnapshotPreviousIo[pid] = baseline;
                    }
                }

                if (captureLabel != null)
                    captureLabel.Text = L(
                        "Snapshot active. Start your download, upload, copy, extraction, or other data-transfer activity, then click Finish.",
                        "Captura activa. Inicia tu descarga, subida, copia, extracción u otra actividad de transferencia de datos y después pulsa Finalizar.");
                if (countLabel != null)
                    countLabel.Text = L("Activities detected: 0", "Actividades detectadas: 0");

                Button startButton = null;
                Button restartButton = null;
                Button finishButton = null;
                foreach (Control c in captureForm.Controls)
                {
                    if (c is Button && c.Tag as string == "start") startButton = c as Button;
                    else if (c is Button && c.Tag as string == "restart") restartButton = c as Button;
                    else if (c is Button && c.Tag as string == "finish") finishButton = c as Button;
                }
                if (startButton != null) startButton.Enabled = false;
                if (restartButton != null) restartButton.Enabled = true;
                if (finishButton != null) finishButton.Enabled = true;

                if (captureTimer != null)
                {
                    captureTimer.Stop();
                    captureTimer.Dispose();
                }
                captureTimer = new System.Windows.Forms.Timer { Interval = 500 };
                captureTimer.Tick += delegate
                {
                    DateTime now = DateTime.UtcNow;
                    double elapsed = (now - dataActivitySnapshotLastSampleUtc).TotalSeconds;
                    if (elapsed <= 0.05) elapsed = 0.5;
                    dataActivitySnapshotLastSampleUtc = now;

                    HashSet<int> currentPids = GetCurrentProcessIds();
                    foreach (int pid in currentPids)
                    {
                        ProcessIoSnapshot current;
                        if (!TryGetProcessIoSnapshot(pid, out current)) continue;

                        ProcessIoSnapshot previous;
                        if (dataActivitySnapshotPreviousIo.TryGetValue(pid, out previous))
                        {
                            ulong deltaRead = current.ReadTransferCount >= previous.ReadTransferCount
                                ? current.ReadTransferCount - previous.ReadTransferCount : 0;
                            ulong deltaWrite = current.WriteTransferCount >= previous.WriteTransferCount
                                ? current.WriteTransferCount - previous.WriteTransferCount : 0;
                            double readRate = (double)deltaRead / elapsed;
                            double writeRate = (double)deltaWrite / elapsed;
                            double totalRate = readRate + writeRate;

                            if (totalRate >= 8 * 1024)
                            {
                                ProcessTarget pt = GetProcessTargetById(pid);
                                string name = pt != null && !string.IsNullOrEmpty(pt.ProcessName) ? pt.ProcessName : "Process";
                                string direction;
                                if (readRate > writeRate * 1.75)
                                    direction = L("Read activity", "Actividad de lectura");
                                else if (writeRate > readRate * 1.75)
                                    direction = L("Write activity", "Actividad de escritura");
                                else
                                    direction = L("Read + write activity", "Actividad de lectura + escritura");

                                string classification = BuildDataActivityClassification(pid, readRate, writeRate);
                                string sourceContext = activityShowSource.Checked ? GetDataActivitySourceContext(pid) : "";
                                string destinationContext = activityShowDestination.Checked ? GetDataActivityDestinationContext(pid) : "";
                                string snapshotDisplay = name + " (PID " + pid.ToString(CultureInfo.InvariantCulture) + ") — " + direction + " — " + FormatTransferRate(totalRate);
                                 if (!string.IsNullOrEmpty(classification)) snapshotDisplay += " — " + classification;
                                if (!string.IsNullOrEmpty(sourceContext)) snapshotDisplay += " — " + sourceContext;
                                if (!string.IsNullOrEmpty(destinationContext)) snapshotDisplay += " — " + destinationContext;
                                dataActivitySnapshotCandidates[pid] = new DataActivityTarget
                                {
                                    ProcessId = pid,
                                    ProcessName = name,
                                    ReadBytesPerSecond = readRate,
                                    WriteBytesPerSecond = writeRate,
                                    LastSeenUtc = now,
                                    SourceContext = sourceContext,
                                    DestinationContext = destinationContext,
                                    Display = snapshotDisplay
                                };
                            }
                        }

                        dataActivitySnapshotPreviousIo[pid] = current;
                    }

                    foreach (KeyValuePair<int, ProcessIoSnapshot> kv in new List<KeyValuePair<int, ProcessIoSnapshot>>(dataActivitySnapshotPreviousIo))
                        if (!currentPids.Contains(kv.Key)) dataActivitySnapshotPreviousIo.Remove(kv.Key);

                    if (countLabel != null)
                        countLabel.Text = L(
                            "Activities detected: " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture),
                            "Actividades detectadas: " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture));
                };
                captureTimer.Start();
            };

            Action syncMode = null;
            Action restoreMainDialog = null;

            Action finishDataActivitySnapshot = delegate
            {
                if (captureTimer != null)
                {
                    captureTimer.Stop();
                    captureTimer.Dispose();
                    captureTimer = null;
                }
                if (captureForm != null)
                {
                    try { captureForm.Close(); } catch { }
                    captureForm = null;
                }
                dataActivitySnapshotActive = true;
                activitySnapshotButton.Text = L("Capture again...", "Capturar otra vez...");
                activitySnapshotButton.Enabled = true;
                stopActivityListMonitoring();
                populateDataActivitySnapshotResults();
                ok.Enabled = activityCombo.Items.Count > 0;
                snapshotStatus.Visible = true;
                snapshotStatus.Text = L(
                    "Activity snapshot complete: showing processes that transferred data during the snapshot. " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture) + " activity source(s) captured.",
                    "Captura de actividad completada: se muestran los procesos que transfirieron datos durante la captura. Se capturaron " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture) + " fuente(s) de actividad.");
                restoreMainDialog();
            };

            Action cancelDataActivitySnapshot = delegate
            {
                if (captureTimer != null)
                {
                    captureTimer.Stop();
                    captureTimer.Dispose();
                    captureTimer = null;
                }
                if (captureForm != null)
                {
                    try { captureForm.Close(); } catch { }
                    captureForm = null;
                }
                clearDataActivitySnapshot();
                snapshotStatus.Visible = false;
                activityCombo.Items.Clear();
                activitySnapshotButton.Text = L("Capture new...", "Capturar...");
                activitySnapshotButton.Enabled = true;
                ok.Enabled = false;
                beginActivityListMonitoring();
                restoreMainDialog();
            };

            Action populateWindows = delegate
            {
                IntPtr selectedHandle = IntPtr.Zero;
                WindowTarget selectedTarget = windowCombo.SelectedItem as WindowTarget;
                if (selectedTarget != null) selectedHandle = selectedTarget.Handle;
                windowCombo.Items.Clear();

                foreach (WindowTarget wt in EnumerateWindowTargets()) windowCombo.Items.Add(wt);

                if (selectedHandle != IntPtr.Zero)
                {
                    for (int i = 0; i < windowCombo.Items.Count; i++)
                    {
                        WindowTarget wt = windowCombo.Items[i] as WindowTarget;
                        if (wt != null && wt.Handle == selectedHandle) { windowCombo.SelectedIndex = i; break; }
                    }
                }
                if (windowCombo.SelectedIndex < 0) windowCombo.SelectedIndex = -1;
            };

            Action populateAllProcesses = delegate
            {
                int selectedPid = 0;
                ProcessTarget selectedTarget = processCombo.SelectedItem as ProcessTarget;
                if (selectedTarget != null) selectedPid = selectedTarget.ProcessId;
                processCombo.Items.Clear();

                foreach (ProcessTarget pt in EnumerateProcessTargets()) processCombo.Items.Add(pt);

                if (selectedPid != 0)
                {
                    for (int i = 0; i < processCombo.Items.Count; i++)
                    {
                        ProcessTarget pt = processCombo.Items[i] as ProcessTarget;
                        if (pt != null && pt.ProcessId == selectedPid) { processCombo.SelectedIndex = i; break; }
                    }
                }
                if (processCombo.SelectedIndex < 0) processCombo.SelectedIndex = -1;
            };

            Action populateSnapshotProcesses = delegate
            {
                int selectedPid = 0;
                ProcessTarget selectedTarget = processCombo.SelectedItem as ProcessTarget;
                if (selectedTarget != null) selectedPid = selectedTarget.ProcessId;
                processCombo.Items.Clear();

                var live = new List<ProcessTarget>();
                foreach (KeyValuePair<int, ProcessTarget> kv in snapshotProcesses)
                {
                    if (IsProcessRunning(kv.Key)) live.Add(kv.Value);
                }
                live.Sort(delegate (ProcessTarget a, ProcessTarget b)
                {
                    int c = string.Compare(a.ProcessName, b.ProcessName, StringComparison.CurrentCultureIgnoreCase);
                    return c != 0 ? c : a.ProcessId.CompareTo(b.ProcessId);
                });

                foreach (ProcessTarget pt in live) processCombo.Items.Add(pt);

                if (selectedPid != 0)
                {
                    for (int i = 0; i < processCombo.Items.Count; i++)
                    {
                        ProcessTarget pt = processCombo.Items[i] as ProcessTarget;
                        if (pt != null && pt.ProcessId == selectedPid) { processCombo.SelectedIndex = i; break; }
                    }
                }
                if (processCombo.SelectedIndex < 0 && processCombo.Items.Count > 0) processCombo.SelectedIndex = 0;
            };

            Action updateSnapshotStatus = delegate
            {
                bool showSnapshotEndMode = processRadio.Checked && processSnapshotActive;
                snapshotEndModeLabel.Visible = showSnapshotEndMode;
                snapshotEndModeCombo.Visible = showSnapshotEndMode;

                if (!processSnapshotActive)
                {
                    snapshotStatus.Visible = false;
                    return;
                }

                snapshotStatus.Visible = true;
                snapshotStatus.Text = L(
                    "Snapshot complete: showing only processes that started after the snapshot baseline. " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture) + " new process(es) captured.",
                    "Captura completada: solo se muestran los procesos iniciados después de la línea base. Se capturaron " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture) + " proceso(s) nuevo(s).");
            };

            restoreMainDialog = delegate
            {
                try
                {
                    if (f == null || f.IsDisposed) return;

                    // Re-apply the current mode/layout before showing the form again.
                    // This is important after the modal snapshot window has been
                    // displayed: controls that share positions across trigger modes
                    // can otherwise leave stale pixels behind on the first restore.
                    if (syncMode != null) syncMode();

                    f.SuspendLayout();
                    f.WindowState = FormWindowState.Normal;
                    if (!f.Visible) f.Visible = true;
                    f.ResumeLayout(true);

                    // Force a full native repaint of the form and every child window.
                    // Using WM_SETREDRAW + RedrawWindow is more reliable here than
                    // refreshing individual controls after a modal/minimized restore.
                    if (f.IsHandleCreated)
                    {
                        SendMessage(f.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
                        SendMessage(f.Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                        RedrawWindow(f.Handle, IntPtr.Zero, IntPtr.Zero,
                            RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
                    }

                    f.Invalidate(true);
                    f.Update();
                    f.Refresh();
                    f.BringToFront();
                    SetActiveWindow(f.Handle);
                    SetForegroundWindow(f.Handle);
                    f.Activate();

                    // One deferred pass handles the final WM_CLOSE/WM_SHOWWINDOW
                    // traffic from the snapshot popup before repainting once more.
                    f.BeginInvoke(new MethodInvoker(delegate
                    {
                        try
                        {
                            if (f == null || f.IsDisposed) return;
                            if (syncMode != null) syncMode();
                            f.PerformLayout();
                            if (f.IsHandleCreated)
                                RedrawWindow(f.Handle, IntPtr.Zero, IntPtr.Zero,
                                    RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
                            f.Invalidate(true);
                            f.Update();
                            f.Refresh();
                            f.BringToFront();
                            SetActiveWindow(f.Handle);
                            SetForegroundWindow(f.Handle);
                            f.Activate();
                        }
                        catch { }
                    }));
                }
                catch { }
            };

            Action finishSnapshot = delegate
            {
                if (captureTimer != null)
                {
                    captureTimer.Stop();
                    captureTimer.Dispose();
                    captureTimer = null;
                }
                if (captureForm != null)
                {
                    try { captureForm.Close(); } catch { }
                    captureForm = null;
                }
                processSnapshotActive = true;
                processSnapshotButton.Text = L("Capture again...", "Capturar otra vez...");
                processSnapshotButton.Enabled = true;
                populateSnapshotProcesses();
                ok.Enabled = processCombo.Items.Count > 0;
                updateSnapshotStatus();

                // The main Temporary Always On dialog is intentionally hidden while
                // the snapshot popup is active. Only after Finish is clicked do we
                // bring the setup dialog back to the foreground.
                restoreMainDialog();
            };

            Action cancelSnapshot = delegate
            {
                if (captureTimer != null)
                {
                    captureTimer.Stop();
                    captureTimer.Dispose();
                    captureTimer = null;
                }
                if (captureForm != null)
                {
                    try { captureForm.Close(); } catch { }
                    captureForm = null;
                }
                snapshotProcesses.Clear();
                processSnapshotActive = false;
                snapshotStatus.Visible = false;
                // Process end-trigger choices remain available even when no snapshot
                // is active: selected process and selected executable family.
                snapshotEndModeLabel.Visible = processRadio.Checked;
                snapshotEndModeCombo.Visible = processRadio.Checked;
                snapshotEndModeCombo.Items.Clear();
                snapshotEndModeCombo.Items.Add(L("When selected process ends", "Cuando termine el proceso seleccionado"));
                snapshotEndModeCombo.Items.Add(L("When selected executable family ends", "Cuando termine la familia del ejecutable seleccionado"));
                snapshotEndModeCombo.SelectedIndex = 0;
                processCombo.Items.Clear();
                processSnapshotButton.Text = L("Capture new...", "Capturar...");
                processSnapshotButton.Enabled = true;
                ok.Enabled = true;

                // Canceling the popup is also a request to return to the main
                // Temporary Always On setup dialog.
                restoreMainDialog();
            };

            Action beginSnapshotCapture = delegate
            {
                snapshotBaseline = GetCurrentProcessIds();
                snapshotProcesses.Clear();
                processSnapshotActive = false;
                snapshotStatus.Visible = false;
                snapshotEndModeLabel.Visible = false;
                snapshotEndModeCombo.Visible = false;
                processCombo.Items.Clear();
                ok.Enabled = false;

                if (captureForm == null) return;

                captureForm.Text = L("Process snapshot", "Captura de procesos");
                Label captureLabel = null;
                Label countLabel = null;
                foreach (Control c in captureForm.Controls)
                {
                    if (c is Label && c.Tag as string == "capture") captureLabel = c as Label;
                    else if (c is Label && c.Tag as string == "count") countLabel = c as Label;
                }
                if (captureLabel != null)
                    captureLabel.Text = L(
                        "Snapshot active. Start the application or process you want to monitor, then click Finish.",
                        "Captura activa. Inicia la aplicación o proceso que quieres vigilar y después pulsa Finalizar.");
                if (countLabel != null)
                    countLabel.Text = L("New processes: 0", "Procesos nuevos: 0");

                Button startButton = null;
                Button restartButton = null;
                Button finishButton = null;
                foreach (Control c in captureForm.Controls)
                {
                    if (c is Button && c.Tag as string == "start") startButton = c as Button;
                    else if (c is Button && c.Tag as string == "restart") restartButton = c as Button;
                    else if (c is Button && c.Tag as string == "finish") finishButton = c as Button;
                }
                if (startButton != null) startButton.Enabled = false;
                if (restartButton != null) restartButton.Enabled = true;
                if (finishButton != null) finishButton.Enabled = true;

                captureTimer = new System.Windows.Forms.Timer { Interval = 500 };
                captureTimer.Tick += delegate
                {
                    // Performance optimized capture loop:
                    // 1) enumerate only currently running process IDs;
                    // 2) compare them with the baseline;
                    // 3) collect full process/app/window context only once for genuinely new PIDs.
                    HashSet<int> currentPids = GetCurrentProcessIds();
                    foreach (int pid in currentPids)
                    {
                        if (snapshotBaseline.Contains(pid) || snapshotProcesses.ContainsKey(pid))
                            continue;

                        ProcessTarget target = GetProcessTargetById(pid);
                        if (target != null)
                            snapshotProcesses[pid] = target;
                    }

                    if (countLabel != null)
                        countLabel.Text = L(
                            "New processes: " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture),
                            "Procesos nuevos: " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture));
                };
                captureTimer.Start();
            };

            Action openSnapshotWindow = delegate
            {
                if (captureForm != null)
                {
                    try { captureForm.Activate(); } catch { }
                    return;
                }

                bool openingActivitySnapshot = activityRadio.Checked;
                Button activeSnapshotButton = openingActivitySnapshot ? activitySnapshotButton : processSnapshotButton;
                activeSnapshotButton.Text = activeSnapshotButton.Text == L("Capture again...", "Capturar otra vez...")
                    ? L("Capture again...", "Capturar otra vez...") : L("Capture new...", "Capturar...");
                activeSnapshotButton.Enabled = false;
                ok.Enabled = openingActivitySnapshot
                    ? (dataActivitySnapshotActive && activityCombo.Items.Count > 0)
                    : (processSnapshotActive && processCombo.Items.Count > 0);

                captureForm = new Form
                {
                    Text = openingActivitySnapshot
                        ? L("Data transfer snapshot", "Captura de transferencia de datos")
                        : L("Process snapshot", "Captura de procesos"),
                    FormBorderStyle = FormBorderStyle.FixedToolWindow,
                    StartPosition = FormStartPosition.Manual,
                    ShowInTaskbar = false,
                    TopMost = true,
                    ClientSize = new Size(520, 175)
                };
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int desiredLeft = wa.Right - captureForm.Width - 18;
                int desiredTop = wa.Bottom - captureForm.Height - 18;
                captureForm.Left = Math.Max(wa.Left + 10, Math.Min(desiredLeft, wa.Right - captureForm.Width - 10));
                captureForm.Top = Math.Max(wa.Top + 10, Math.Min(desiredTop, wa.Bottom - captureForm.Height - 10));

                Label captureLabel = new Label
                {
                    Left = 14, Top = 12, Width = 492, Height = 58,
                    Text = openingActivitySnapshot
                        ? L(
                            "Ready. Click Start to capture the current I/O baseline. Then start your download, upload, copy, extraction, or other transfer and click Finish. Use Re-start to try again.",
                            "Listo. Pulsa Iniciar para capturar la línea base de E/S. Después inicia la descarga, subida, copia, extracción u otra transferencia y pulsa Finalizar. Usa Reiniciar para volver a intentarlo.")
                        : L(
                            "Ready. Click Start to capture the current process baseline. Then launch your target and click Finish. Use Re-start to take a fresh baseline and try again.",
                            "Listo. Pulsa Iniciar para capturar la línea base actual. Después inicia tu objetivo y pulsa Finalizar. Usa Reiniciar para tomar una nueva línea base y volver a intentarlo."),
                    AutoSize = false,
                    Tag = "capture"
                };
                captureForm.Controls.Add(captureLabel);

                Label countLabel = new Label
                {
                    Left = 14, Top = 76, Width = 140, Height = 20,
                    Text = openingActivitySnapshot ? L("Activities detected: 0", "Actividades detectadas: 0") : L("New processes: 0", "Procesos nuevos: 0"),
                    Tag = "count"
                };
                captureForm.Controls.Add(countLabel);

                // Keep the action buttons on a separate row below the status text.
                // This prevents the process-count label from overlapping Start.
                Button startButton = new Button
                {
                    Left = 150, Top = 105, Width = 78, Height = 30,
                    Text = L("Start", "Iniciar"),
                    Tag = "start"
                };
                Button restartButton = new Button
                {
                    Left = 234, Top = 105, Width = 82, Height = 30,
                    Text = L("Re-start", "Reiniciar"),
                    Enabled = false,
                    Tag = "restart"
                };
                Button finishButton = new Button
                {
                    Left = 322, Top = 105, Width = 76, Height = 30,
                    Text = L("Finish", "Finalizar"),
                    Enabled = false,
                    Tag = "finish"
                };
                Button cancelCapture = new Button
                {
                    Left = 404, Top = 105, Width = 88, Height = 30,
                    Text = L("Cancel", "Cancelar")
                };
                captureForm.Controls.Add(startButton);
                captureForm.Controls.Add(restartButton);
                captureForm.Controls.Add(finishButton);
                captureForm.Controls.Add(cancelCapture);

                startButton.Click += delegate { if (openingActivitySnapshot) beginDataActivitySnapshotCapture(); else beginSnapshotCapture(); };
                restartButton.Click += delegate { if (openingActivitySnapshot) beginDataActivitySnapshotCapture(); else beginSnapshotCapture(); };
                finishButton.Click += delegate
                {
                    if (captureTimer == null) return;
                    if (openingActivitySnapshot) finishDataActivitySnapshot();
                    else { processSnapshotActive = true; finishSnapshot(); }
                };
                cancelCapture.Click += delegate { if (openingActivitySnapshot) cancelDataActivitySnapshot(); else cancelSnapshot(); };
                captureForm.FormClosed += delegate
                {
                    bool wasActive = openingActivitySnapshot ? dataActivitySnapshotActive : processSnapshotActive;
                    if (captureTimer != null)
                    {
                        captureTimer.Stop();
                        captureTimer.Dispose();
                        captureTimer = null;
                    }
                    captureForm = null;
                    if (!wasActive)
                    {
                        if (openingActivitySnapshot) cancelDataActivitySnapshot();
                        else
                        {
                            processSnapshotButton.Text = L("Capture new...", "Capturar...");
                            processSnapshotButton.Enabled = true;
                            ok.Enabled = processSnapshotActive && processCombo.Items.Count > 0;
                            // Closing the popup via its X button behaves like Cancel.
                            restoreMainDialog();
                        }
                    }
                };

                // Minimize the main setup dialog while the snapshot popup is open.
                // Keeping the modal form alive (instead of Hide()) makes returning
                // to the configuration dialog reliable. ShowInTaskbar=false keeps
                // the minimized main dialog out of the taskbar.
                try
                {
                    f.WindowState = FormWindowState.Minimized;
                    f.Update();
                }
                catch { }

                captureForm.Show();
                captureForm.BringToFront();
                SetActiveWindow(captureForm.Handle);
                SetForegroundWindow(captureForm.Handle);
                captureForm.Activate();
                activeSnapshotButton.Enabled = true;
            };

            if (inspect == null) populateWindows();
            else
            {
                windowCombo.Items.Add(new WindowTarget { Title = "Example document", Display = "Example document" });
                processCombo.Items.Add(new ProcessTarget { Display = "Example application", ProcessName = "Example" });
                activityCombo.Items.Add(new DataActivityTarget { Display = "Example copy", ProcessName = "Example" });
            }
            Action syncEndAction = delegate
            {
                bool useReturnSlot = endActionCombo.SelectedIndex == (int)TemporaryEndAction.ReturnToSlot;
                returnLabel.Visible = useReturnSlot;
                returnCombo.Visible = useReturnSlot;
            };

            Action updateSummary = delegate { };
            syncMode = delegate
            {
                bool isWindowMode = windowRadio.Checked;
                bool isProcessMode = processRadio.Checked;
                bool isActivityMode = activityRadio.Checked;
                bool hasSnapshot = isProcessMode && processSnapshotActive;
                bool hasActivitySnapshot = isActivityMode && dataActivitySnapshotActive;

                windowCombo.Visible = isWindowMode;
                processCombo.Visible = isProcessMode;
                activityCombo.Visible = isActivityMode;
                refreshTargets.Visible = true;
                processSnapshotButton.Visible = isProcessMode;
                activitySnapshotButton.Visible = isActivityMode;

                // Process end-trigger choices: the two basic choices are always available;
                // the snapshot-specific choices are added only after a process snapshot.
                int processEndIndex = snapshotEndModeCombo.SelectedIndex;
                snapshotEndModeCombo.Items.Clear();
                snapshotEndModeCombo.Items.Add(L("When selected process ends", "Cuando termine el proceso seleccionado"));
                snapshotEndModeCombo.Items.Add(L("When selected executable family ends", "Cuando termine la familia del ejecutable seleccionado"));
                if (hasSnapshot)
                {
                    snapshotEndModeCombo.Items.Add(L("When all snapshotted processes end", "Cuando terminen todos los procesos capturados"));
                    snapshotEndModeCombo.Items.Add(L("When executable family AND all snapshotted processes end", "Cuando termine la familia del ejecutable Y todos los procesos capturados"));
                }
                snapshotEndModeLabel.Visible = isProcessMode;
                snapshotEndModeCombo.Visible = isProcessMode;
                snapshotEndModeCombo.SelectedIndex = Math.Max(0, Math.Min(processEndIndex < 0 ? 0 : processEndIndex, snapshotEndModeCombo.Items.Count - 1));

                // Data Activity end-trigger choices: selected transfer/family are always
                // available; the all-snapshotted choice becomes available after a snapshot.
                int activityEndIndex = activityEndModeCombo.SelectedIndex;
                activityEndModeCombo.Items.Clear();
                activityEndModeCombo.Items.Add(L("When selected data transfer ends", "Cuando termine la transferencia de datos seleccionada"));
                activityEndModeCombo.Items.Add(L("When selected data transfer activity family ends", "Cuando termine la familia de actividad de transferencia seleccionada"));
                if (hasActivitySnapshot)
                    activityEndModeCombo.Items.Add(L("When all snapshotted data transfers end", "Cuando terminen todas las transferencias de datos capturadas"));
                activityEndModeLabel.Visible = isActivityMode;
                activityEndModeCombo.Visible = isActivityMode;
                activityEndModeCombo.SelectedIndex = Math.Max(0, Math.Min(activityEndIndex < 0 ? 0 : activityEndIndex, activityEndModeCombo.Items.Count - 1));

                snapshotStatus.Visible = hasSnapshot || hasActivitySnapshot;
                if (hasSnapshot)
                {
                    snapshotStatus.Text = L(
                        "Snapshot complete: showing only processes that started after the snapshot baseline. " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture) + " new process(es) captured.",
                        "Captura completada: solo se muestran los procesos iniciados después de la línea base. Se capturaron " + snapshotProcesses.Count.ToString(CultureInfo.InvariantCulture) + " proceso(s) nuevo(s).");
                }
                else if (hasActivitySnapshot)
                {
                    snapshotStatus.Text = L(
                        "Activity snapshot complete: showing transfer/activity sources detected during the snapshot. " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture) + " source(s) captured.",
                        "Captura de actividad completada: se muestran las fuentes de transferencia/actividad detectadas durante la captura. Se capturaron " + dataActivitySnapshotCandidates.Count.ToString(CultureInfo.InvariantCulture) + " fuente(s).");
                }
                else
                {
                    snapshotStatus.Text = "";
                }

                activityTargetLabel.Visible = isActivityMode;
                activityShowSource.Visible = isActivityMode;
                activityShowDestination.Visible = isActivityMode;
                dataInfo.Visible = isActivityMode;
                targetHint.Visible = !isActivityMode;

                if (!isActivityMode) stopActivityListMonitoring();
                else if (inspect == null)
                {
                    if (dataActivitySnapshotActive)
                    {
                        stopActivityListMonitoring();
                        populateDataActivitySnapshotResults();
                    }
                    else beginActivityListMonitoring();
                }

                targetHint.Text = isWindowMode
                    ? L("The session ends when this window closes. You can minimize it.", "La sesi\u00f3n termina cuando cierras esa ventana. Puedes minimizarla.")
                    : L("Pick one process or all processes with the same executable name. Capture is optional.", "Elige un proceso o todos los que comparten nombre de ejecutable. Capturar es opcional.");
                updateSummary();
            };
            windowRadio.CheckedChanged += delegate { if (windowRadio.Checked) syncMode(); };
            processRadio.CheckedChanged += delegate
            {
                if (!processRadio.Checked) return;
                if (inspect == null && processCombo.Items.Count == 0) populateAllProcesses();
                syncMode();
            };
            activityRadio.CheckedChanged += delegate { if (activityRadio.Checked) syncMode(); };
            endActionCombo.SelectedIndexChanged += delegate { syncEndAction(); };
            refreshTargets.Click += delegate
            {
                if (windowRadio.Checked) populateWindows();
                else if (activityRadio.Checked)
                {
                    if (dataActivitySnapshotActive) populateDataActivitySnapshotResults();
                    else populateDataActivityCandidates();
                }
                else if (processSnapshotActive) populateSnapshotProcesses();
                else populateAllProcesses();
            };
            processSnapshotButton.Click += delegate { if (processRadio.Checked) openSnapshotWindow(); };
            activitySnapshotButton.Click += delegate { if (activityRadio.Checked) openSnapshotWindow(); };
            activityShowSource.CheckedChanged += delegate
            {
                if (!activityRadio.Checked) return;
                if (dataActivitySnapshotActive) populateDataActivitySnapshotResults();
                else populateDataActivityCandidates();
            };
            activityShowDestination.CheckedChanged += delegate
            {
                if (!activityRadio.Checked) return;
                if (dataActivitySnapshotActive) populateDataActivitySnapshotResults();
                else populateDataActivityCandidates();
            };
            updateSummary = SetupTemporaryWizard(f, intro, triggerModePanel, windowRadio, processRadio, activityRadio,
                windowCombo, processCombo, activityCombo, refreshTargets, processSnapshotButton, activitySnapshotButton,
                snapshotStatus, snapshotEndModeLabel, snapshotEndModeCombo, activityEndModeLabel, activityEndModeCombo,
                activityTargetLabel, activityShowSource, activityShowDestination, dataInfo, targetHint,
                endActionLabel, endActionCombo, returnLabel, returnCombo, displayOffCheck, displayOffModePanel,
                displayOffAfter, displayOffMinutes, screenSaverCheck, screenSaverImmediately, screenSaverHint, ok, cancel);
            syncMode();
            syncEndAction();
            updateSummary();

            f.FormClosed += delegate
            {
                try { if (captureTimer != null) { captureTimer.Stop(); captureTimer.Dispose(); captureTimer = null; } } catch { }
                try { if (captureForm != null) captureForm.Close(); } catch { }
                try { stopActivityListMonitoring(); } catch { }
            };

            ok.Click += delegate
            {
                if (!ValidateTemporaryScreenSaverStart(f, screenSaverBaseGuid, ReadTemporarySaverChoice(screenSaverCheck))) return;
                TemporaryEndAction endAction = (TemporaryEndAction)Math.Max(0, endActionCombo.SelectedIndex);
                char returnSlot = '\0';
                string returnGuid = "";

                if (endAction == TemporaryEndAction.ReturnToSlot)
                {
                    if (returnCombo.SelectedIndex < 0 || returnItems.Count == 0)
                    {
                        MessageBox.Show(f, L("Select a return slot.", "Selecciona una ranura de retorno."));
                        return;
                    }

                    returnSlot = returnItems[returnCombo.SelectedIndex].Item1;
                    returnGuid = returnItems[returnCombo.SelectedIndex].Item2;

                }

                if (windowRadio.Checked)
                {
                    WindowTarget wt = windowCombo.SelectedItem as WindowTarget;
                    if (wt == null || !WindowStillBelongsToProcess(wt.Handle, wt.ProcessId))
                    {
                        MessageBox.Show(f, L("Select an open window.", "Selecciona una ventana abierta."));
                        return;
                    }

                    _temporaryTrigger = TemporaryAlwaysOnTrigger.Window;
                    _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.ProcessFamily;
                    _temporaryDataActivityPreviousIo.Clear();
                    _temporarySnapshotProcessIds.Clear();
                    _temporaryWindowHandle = wt.Handle;
                    _temporaryProcessId = wt.ProcessId;
                    _temporaryProcessName = "";
                    _temporaryTriggerDescription = wt.Title;
                }
                else if (processRadio.Checked)
                {
                    ProcessTarget pt = processCombo.SelectedItem as ProcessTarget;
                    if (pt == null)
                    {
                        MessageBox.Show(f,
                            L("Select a running process. Use Snapshot… to capture only processes started after a baseline.",
                              "Selecciona un proceso en ejecución. Usa Captura… para mostrar solo los procesos iniciados después de una línea base."));
                        return;
                    }
                    if (!IsProcessRunning(pt.ProcessId))
                    {
                        MessageBox.Show(f, L("That process is no longer running. Refresh the list and choose it again.", "Ese proceso ya no está ejecutándose. Actualiza la lista y vuelve a elegirlo."));
                        return;
                    }

                    _temporaryTrigger = TemporaryAlwaysOnTrigger.Process;
                    _temporaryWindowHandle = IntPtr.Zero;
                    _temporaryProcessId = pt.ProcessId;
                    _temporaryProcessName = pt.ProcessName ?? "";
                    _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
                    _temporarySnapshotProcessIds.Clear();

                    if (processSnapshotActive)
                    {
                        switch (snapshotEndModeCombo.SelectedIndex)
                        {
                            case 0: _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.SnapshotSelected; break;
                            case 1: _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.SnapshotFamily; break;
                            case 2: _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.SnapshotAll; break;
                            case 3: _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.SnapshotFamilyAndAll; break;
                            default: _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.SnapshotSelected; break;
                        }
                        foreach (KeyValuePair<int, ProcessTarget> kv in snapshotProcesses)
                            _temporarySnapshotProcessIds.Add(kv.Key);
                    }
                    else
                    {
                        _temporaryProcessMonitorMode = snapshotEndModeCombo.SelectedIndex == 0
                            ? TemporaryProcessMonitorMode.SnapshotSelected : TemporaryProcessMonitorMode.ProcessFamily;
                    }
                    _temporaryTriggerDescription = pt.Display;
                }
                else
                {
                    DataActivityTarget dat = activityCombo.SelectedItem as DataActivityTarget;
                    if (dat == null)
                    {
                        MessageBox.Show(f,
                            L("Start or refresh a transfer/activity, then select it from the detected activity list.",
                              "Inicia o actualiza una transferencia/actividad y selecciónala en la lista de actividad detectada."));
                        return;
                    }
                    bool sourceRunning = IsProcessRunning(dat.ProcessId);
                    if (!sourceRunning && !IsProcessFamilyRunningForName(dat.ProcessName))
                    {
                        MessageBox.Show(f, L("That activity source is no longer running. Refresh the list and choose it again.", "La fuente de actividad ya no está ejecutándose. Actualiza la lista y vuelve a elegirla."));
                        return;
                    }

                    _temporaryTrigger = TemporaryAlwaysOnTrigger.DataActivity;
                    _temporaryWindowHandle = IntPtr.Zero;
                    _temporaryProcessId = dat.ProcessId;
                    _temporaryProcessName = dat.ProcessName ?? "";
                    _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.ProcessFamily;
                    _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
                    _temporarySnapshotProcessIds.Clear();

                    // Simple, opinionated defaults: no extra configuration is required
                    // in the dialog. The selected executable family is monitored for
                    // sustained read/write I/O activity.
                    if (dataActivitySnapshotActive)
                    {
                        if (activityEndModeCombo.SelectedIndex == 2)
                            _temporaryDataActivityScope = TemporaryDataActivityScope.SnapshotAll;
                        else if (activityEndModeCombo.SelectedIndex == 1)
                            _temporaryDataActivityScope = TemporaryDataActivityScope.SelectedFamily;
                        else
                            _temporaryDataActivityScope = TemporaryDataActivityScope.SelectedProcess;
                        foreach (KeyValuePair<int, DataActivityTarget> kv in dataActivitySnapshotCandidates)
                            _temporarySnapshotProcessIds.Add(kv.Key);
                    }
                    else
                    {
                        _temporaryDataActivityScope = activityEndModeCombo.SelectedIndex == 0
                            ? TemporaryDataActivityScope.SelectedProcess : TemporaryDataActivityScope.SelectedFamily;
                    }
                    _temporaryDataActivityDirection = TemporaryDataActivityDirection.ReadWrite;
                    _temporaryDataActivityThresholdBytesPerSecond = 16 * 1024;
                    _temporaryDataActivityQuietSeconds = 5;
                    _temporaryDataActivityHasSeenActivity = false;
                    _transferPhase = TransferPhase.Waiting;
                    _temporaryDataActivityLastActiveUtc = DateTime.MinValue;
                    _temporaryDataActivityLastSampleUtc = DateTime.MinValue;
                    _temporaryDataActivityPreviousIo.Clear();
                    _temporaryTriggerDescription = dat.Display;
                }

                if ((endAction == TemporaryEndAction.Restart || endAction == TemporaryEndAction.ShutDown) &&
                    MessageBox.Show(f, L("Windows will " + (endAction == TemporaryEndAction.Restart ? "restart" : "shut down") +
                        " when this session ends. Unsaved work may be lost. Start this session?",
                        "Windows se " + (endAction == TemporaryEndAction.Restart ? "reiniciar\u00e1" : "apagar\u00e1") +
                        " cuando termine la sesi\u00f3n. Puedes perder los cambios sin guardar. \u00bfIniciar la sesi\u00f3n?"),
                        L("Confirm end action", "Confirmar acci\u00f3n final"),
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;

                try { stopActivityListMonitoring(); } catch { }
                if (_temporaryTrigger == TemporaryAlwaysOnTrigger.DataActivity)
                {
                    activitySnapshotButton.Text = L("Capture new...", "Capturar...");
                }

                _temporaryReturnGuid = returnGuid;
                _temporaryReturnSlot = returnSlot;
                _temporaryEndAction = endAction;
                ConfigureTemporaryDisplayOff(displayOffCheck.Checked,
                    displayOffCheck.Checked && displayOffAfter.Checked ? (int)displayOffMinutes.Value : 0);
                if (!ConfigureTemporaryImmediateScreenSaver(screenSaverImmediately.Checked))
                {
                    MessageBox.Show(f, L("Choose immediate screen saver or immediate display-off. You can combine screen saver with delayed display-off.",
                        "Elige el protector inmediato o el apagado inmediato. Puedes combinar el protector con un apagado posterior."));
                    return;
                }
                _temporaryAlwaysOnActive = true;

                EnsureTemporaryTimer();
                if (!AcquireTemporaryAwakeRequest())
                {
                    ClearTemporaryAlwaysOnState();
                    MessageBox.Show(f, L("Windows could not start the keep-awake request.", "Windows no pudo iniciar la solicitud para mantener el equipo despierto."));
                    return;
                }
                if (!StartTemporaryScreenSaverSession(screenSaverBaseGuid, ReadTemporarySaverChoice(screenSaverCheck)))
                {
                    ClearTemporaryAlwaysOnState();
                    MessageBox.Show(f, L("Windows could not apply the screen saver choice.", "Windows no pudo aplicar la opción del protector de pantalla."));
                    return;
                }
                _transferUnreadableSince = null;
                _transferExpired = false;
                _temporaryDuration.Restart();
                UpdateTrayIcon();
                f.DialogResult = DialogResult.OK;
                f.Close();

                if (_temporaryAlwaysOnActive)
                {
                    _temporaryAlwaysOnTimer.Start();
                    ArmTemporaryImmediateScreenSaver();
                    CheckTemporaryAlwaysOnDisplayOff();
                }
            };

            if (inspect == null) f.ShowDialog(); else inspect(f);
        }
    }

    private string FindGuidForPlanNameOrManagedAlwaysOn()
    {
        // Prefer the actual installed plan named "Always On". This makes the
        // temporary feature work regardless of which slot is currently active
        // and also survives cases where the managed GUID changed or an older
        // test build provisioned the plan differently.
        foreach (Plan p in plans)
            if (string.Equals(p.Name, "Always On", StringComparison.OrdinalIgnoreCase))
                return p.Guid;

        string managed = MANAGED_ALWAYS_ON.ToString();
        foreach (Plan p in plans)
            if (string.Equals(p.Guid, managed, StringComparison.OrdinalIgnoreCase))
                return p.Guid;

        return "";
    }

    private List<WindowTarget> EnumerateWindowTargets()
    {
        var result = new List<WindowTarget>();
        try
        {
            int ownPid = Process.GetCurrentProcess().Id;
            EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd) || !IsWindow(hWnd)) return true;
                    int length = GetWindowTextLength(hWnd);
                    if (length <= 0) return true;
                    StringBuilder sb = new StringBuilder(length + 1);
                    GetWindowText(hWnd, sb, sb.Capacity);
                    string title = sb.ToString().Trim();
                    if (string.IsNullOrEmpty(title)) return true;

                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (pid == 0 || pid == (uint)ownPid) return true;

                    string processName = "Process";
                    try { using (Process p = Process.GetProcessById((int)pid)) processName = p.ProcessName; } catch { }

                    result.Add(new WindowTarget
                    {
                        Handle = hWnd,
                        ProcessId = (int)pid,
                        Title = title,
                        ProcessName = processName,
                        Display = title + "  [" + processName + "]"
                    });
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            result.Sort(delegate (WindowTarget a, WindowTarget b) { return string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase); });
        }
        catch { }
        return result;
    }

    private HashSet<int> GetCurrentProcessIds()
    {
        var result = new HashSet<int>();
        try
        {
            int ownPid = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id != ownPid) result.Add(p.Id);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
        return result;
    }

    // Windows does not expose a universal, reliable "current activity" field for
    // arbitrary processes (for example, downloading/copying/media-playing). We
    // therefore expose the strongest generic context available without guessing:
    // main-window title plus executable ProductName/FileDescription/CompanyName.
    private string GetProcessRelatedInfo(Process p)
    {
        var parts = new List<string>();
        try
        {
            string windowTitle = (p.MainWindowTitle ?? "").Trim();
            if (!string.IsNullOrEmpty(windowTitle))
                parts.Add(L("window: ", "ventana: ") + windowTitle);
        }
        catch { }

        try
        {
            ProcessModule module = p.MainModule;
            if (module != null && module.FileVersionInfo != null)
            {
                FileVersionInfo vi = module.FileVersionInfo;
                string product = (vi.ProductName ?? "").Trim();
                string description = (vi.FileDescription ?? "").Trim();
                string company = (vi.CompanyName ?? "").Trim();

                if (!string.IsNullOrEmpty(product) && !parts.Contains(product))
                    parts.Add(product);

                if (!string.IsNullOrEmpty(description) &&
                    !string.Equals(description, product, StringComparison.CurrentCultureIgnoreCase) &&
                    !parts.Contains(description))
                    parts.Add(description);

                if (string.IsNullOrEmpty(product) && !string.IsNullOrEmpty(company))
                    parts.Add(company);
            }
        }
        catch { }

        if (parts.Count == 0)
            return L("system/background process", "proceso del sistema/en segundo plano");

        return string.Join(" — ", parts.ToArray());
    }

    private ProcessTarget GetProcessTargetById(int pid)
    {
        if (pid <= 0) return null;

        try
        {
            int ownPid = Process.GetCurrentProcess().Id;
            if (pid == ownPid) return null;

            using (Process p = Process.GetProcessById(pid))
            {
                string name = p.ProcessName;
                if (string.IsNullOrEmpty(name)) return null;

                string related = GetProcessRelatedInfo(p);
                return new ProcessTarget
                {
                    ProcessId = pid,
                    ProcessName = name,
                    RelatedInfo = related,
                    Display = name + ".exe  (PID " +
                              pid.ToString(CultureInfo.InvariantCulture) +
                              ")  —  " + related
                };
            }
        }
        catch
        {
            return null;
        }
    }

    private List<ProcessTarget> EnumerateProcessTargets()
    {
        var result = new List<ProcessTarget>();
        try
        {
            int ownPid = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == ownPid) continue;
                    string name = p.ProcessName;
                    if (string.IsNullOrEmpty(name)) continue;

                    string related = GetProcessRelatedInfo(p);
                    result.Add(new ProcessTarget
                    {
                        ProcessId = p.Id,
                        ProcessName = name,
                        RelatedInfo = related,
                        Display = name + ".exe  (PID " +
                                  p.Id.ToString(CultureInfo.InvariantCulture) +
                                  ")  —  " + related
                    });
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            result.Sort(delegate (ProcessTarget a, ProcessTarget b)
            {
                int c = string.Compare(a.ProcessName, b.ProcessName, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : a.ProcessId.CompareTo(b.ProcessId);
            });
        }
        catch { }
        return result;
    }

    private bool IsProcessRunning(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using (Process p = Process.GetProcessById(pid)) return !p.HasExited;
        }
        catch { return false; }
    }

    private void RunShutdownCommand(bool restart)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                Arguments = restart ? "/r /t 0" : "/s /t 0",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch { }
    }

    private static void TurnDisplayOff()
    {
        try
        {
            UIntPtr result;
            SendMessageTimeout(
                new IntPtr(0xffff),
                WM_SYSCOMMAND,
                SC_MONITORPOWER,
                MONITOR_POWER_OFF,
                SMTO_ABORTIFHUNG,
                1000,
                out result);
        }
        catch { }
    }

    private void ConfigureTemporaryDisplayOff(bool enabled, int delayMinutes)
    {
        _temporaryDisplayOffEnabled = enabled;
        _temporaryDisplayOffDelayMinutes = enabled ? Math.Max(0, delayMinutes) : 0;
        _temporaryDisplayOffTriggered = false;
        _temporaryDisplayOffFailureLogged = false;
        _temporaryDisplayOffDueLocal = DateTime.Now.AddMinutes(_temporaryDisplayOffDelayMinutes);
    }

    private bool _temporaryDisplayOffFailureLogged;

    private bool ProcessTemporaryDisplayOff(DateTime now, Func<bool> prepareScreenSaver, Action turnOff)
    {
        if (!_temporaryAlwaysOnActive || !_temporaryDisplayOffEnabled || _temporaryDisplayOffTriggered) return false;
        if (_temporaryDisplayOffDelayMinutes > 0 && now < _temporaryDisplayOffDueLocal) return false;
        // Disable future screen saver launches before sending the monitor-off command.
        // If Windows rejects the override, leave the request pending for a retry.
        if (!prepareScreenSaver()) return false;
        _temporaryDisplayOffTriggered = true;
        turnOff();
        return true;
    }

    private void CheckTemporaryAlwaysOnDisplayOff()
    {
        ProcessTemporaryDisplayOff(DateTime.Now, delegate
        {
            try
            {
                if (ConfigureScreenSaverDisplayOffGuard(GetActiveSchemeGuid(), ReadWindowsScreenSaver(), SetWindowsScreenSaverRuntimeEnabled) &&
                    ApplyTemporaryAwakeRequest(false, _temporaryAwakeRequestWriter)) return true;
            }
            catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); }
            if (!_temporaryDisplayOffFailureLogged)
            {
                _temporaryDisplayOffFailureLogged = true;
                LogSpecialIntegration("ScreenSaver", "Display-off is pending because Windows could not suppress the saver or release the display keep-awake request.");
            }
            return false;
        }, delegate
        {
            _screenSaverDisplayOffCommandInProgress = true;
            try { TurnDisplayOff(); }
            finally
            {
                // Ignore the input that launched/closed the setup itself.
                _screenSaverDisplayOffInputKnown = TryReadLastInput(out _screenSaverDisplayOffInputTick);
                _screenSaverDisplayOffCommandInProgress = false;
            }
        });
    }

    private bool AreAnyTemporarySnapshotProcessesRunning()
    {
        if (_temporarySnapshotProcessIds == null || _temporarySnapshotProcessIds.Count == 0)
            return false;

        foreach (int pid in _temporarySnapshotProcessIds)
        {
            if (IsProcessRunning(pid)) return true;
        }
        return false;
    }

    private bool AreAllTemporarySnapshotProcessesFinished()
    {
        return !AreAnyTemporarySnapshotProcessesRunning();
    }

    private List<string> GetProcessTcpEndpoints(int pid, bool remote)
    {
        var result = new List<string>();
        if (pid <= 0) return result;
        try
        {
            int size = 0;
            uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size <= 0) return result;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                rc = GetExtendedTcpTable(buffer, ref size, true, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (rc != 0) return result;
                int count = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, 4);
                int rowSize = Marshal.SizeOf(typeof(MibTcpRowOwnerPid));
                for (int i = 0; i < count; i++)
                {
                    MibTcpRowOwnerPid row = (MibTcpRowOwnerPid)Marshal.PtrToStructure(rowPtr, typeof(MibTcpRowOwnerPid));
                    if (row.OwningPid == (uint)pid)
                    {
                        uint addrValue = remote ? row.RemoteAddr : row.LocalAddr;
                        uint portValue = remote ? row.RemotePort : row.LocalPort;
                        if (!remote || addrValue != 0)
                        {
                            IPAddress addr = new IPAddress(addrValue);
                            int port = (ushort)IPAddress.NetworkToHostOrder((short)portValue);
                            string endpoint = addr + ":" + port.ToString(CultureInfo.InvariantCulture);
                            if (!result.Contains(endpoint)) result.Add(endpoint);
                        }
                    }
                    rowPtr = IntPtr.Add(rowPtr, rowSize);
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private string ResolveRemoteHostName(string ip)
    {
        if (string.IsNullOrEmpty(ip)) return "";
        string cached;
        if (_dataActivityDnsCache.TryGetValue(ip, out cached)) return cached;

        string host = "";
        try
        {
            if (ip == "0.0.0.0" || ip == "127.0.0.1") return "";
            IPAddress address;
            if (IPAddress.TryParse(ip, out address))
            {
                IPHostEntry entry = Dns.GetHostEntry(address);
                if (entry != null && !string.IsNullOrEmpty(entry.HostName))
                    host = entry.HostName.Trim().TrimEnd('.');
            }
        }
        catch { }

        _dataActivityDnsCache[ip] = host;
        return host;
    }

    private string GetDataActivityNetworkHostContext(int pid)
    {
        var remote = GetProcessTcpEndpoints(pid, true);
        if (remote.Count == 0) return "";

        var parts = new List<string>();
        int max = Math.Min(4, remote.Count);
        for (int i = 0; i < max; i++)
        {
            string endpoint = remote[i];
            string ip = endpoint;
            int colon = endpoint.LastIndexOf(':');
            if (colon > 0) ip = endpoint.Substring(0, colon);

            string host = ResolveRemoteHostName(ip);
            if (!string.IsNullOrEmpty(host) && !string.Equals(host, ip, StringComparison.OrdinalIgnoreCase))
                parts.Add(host + " (" + endpoint + ")");
            else
                parts.Add(endpoint);
        }
        return string.Join(", ", parts.ToArray());
    }

    private bool IsBrowserProcessName(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        string n = processName.Trim().ToLowerInvariant();
        return n == "msedge" || n == "chrome" || n == "firefox" ||
               n == "brave" || n == "opera" || n == "vivaldi" ||
               n == "chromium" || n == "librewolf" || n == "waterfox";
    }

    private void RefreshRecentTransferPaths()
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _dataActivityRecentPathScanUtc).TotalSeconds < 2) return;
        _dataActivityRecentPathScanUtc = now;
        _dataActivityRecentPaths.Clear();

        var roots = new List<string>();
        try
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string name in new[] { "Downloads", "Desktop", "Documents" })
            {
                string path = Path.Combine(user, name);
                if (Directory.Exists(path)) roots.Add(path);
            }
        }
        catch { }

        try
        {
            string temp = Path.GetTempPath();
            if (Directory.Exists(temp)) roots.Add(temp);
        }
        catch { }

        var candidates = new List<Tuple<DateTime, long, string>>();
        foreach (string root in roots)
        {
            try
            {
                foreach (string file in Directory.GetFiles(root))
                {
                    try
                    {
                        FileInfo fi = new FileInfo(file);
                        if (!fi.Exists) continue;
                        double age = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalSeconds;
                        if (age < 0) age = 0;
                        if (age <= 20)
                            candidates.Add(Tuple.Create(fi.LastWriteTimeUtc, fi.Length, fi.FullName));
                    }
                    catch { }
                }
            }
            catch { }
        }

        candidates.Sort(delegate (Tuple<DateTime, long, string> a, Tuple<DateTime, long, string> b)
        {
            return b.Item1.CompareTo(a.Item1);
        });

        foreach (Tuple<DateTime, long, string> item in candidates)
        {
            string low = item.Item3.ToLowerInvariant();
            bool transferLike = low.EndsWith(".crdownload") || low.EndsWith(".part") ||
                                low.EndsWith(".download") || low.EndsWith(".tmp");
            if (transferLike || _dataActivityRecentPaths.Count < 5)
            {
                bool exists = false;
                foreach (string existing in _dataActivityRecentPaths)
                    if (string.Equals(existing, item.Item3, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                if (!exists) _dataActivityRecentPaths.Add(item.Item3);
            }
            if (_dataActivityRecentPaths.Count >= 5) break;
        }
    }

    private string GetDataActivityRecentLocalContext(int pid)
    {
        RefreshRecentTransferPaths();
        if (_dataActivityRecentPaths.Count == 0) return "";

        string processName = "";
        try { using (Process p = Process.GetProcessById(pid)) processName = p.ProcessName; } catch { }

        if (IsBrowserProcessName(processName))
        {
            foreach (string path in _dataActivityRecentPaths)
            {
                string low = path.ToLowerInvariant();
                if (low.EndsWith(".crdownload") || low.EndsWith(".part") || low.EndsWith(".download"))
                    return path;
            }
        }

        return _dataActivityRecentPaths[0];
    }

    private string BuildDataActivityClassification(int pid, double readRate, double writeRate)
    {
        string processName = "";
        try { using (Process p = Process.GetProcessById(pid)) processName = p.ProcessName; } catch { }

        if (IsBrowserProcessName(processName) && writeRate > Math.Max(8 * 1024, readRate * 1.25))
        {
            string path = GetDataActivityRecentLocalContext(pid);
            if (!string.IsNullOrEmpty(path))
            {
                string low = path.ToLowerInvariant();
                if (low.EndsWith(".crdownload") || low.EndsWith(".part") || low.EndsWith(".download"))
                    return L("likely download", "descarga probable");
            }
        }

        if (IsBrowserProcessName(processName) && readRate > Math.Max(8 * 1024, writeRate * 1.25))
            return L("likely upload/read activity", "actividad probable de subida/lectura");

        return "";
    }

    private void UpdateActivityComboHoverTooltip(ComboBox combo, ToolTip tip, ref int lastIndex)
    {
        if (combo == null || combo.IsDisposed || tip == null) return;
        try
        {
            ComboBoxInfo info = new ComboBoxInfo { cbSize = Marshal.SizeOf(typeof(ComboBoxInfo)) };
            if (!GetComboBoxInfo(combo.Handle, ref info) || info.hwndList == IntPtr.Zero)
            {
                tip.Hide(combo); lastIndex = -1; return;
            }

            Point cursor;
            if (!GetCursorPos(out cursor)) { tip.Hide(combo); lastIndex = -1; return; }

            Rect listRect;
            if (!GetWindowRect(info.hwndList, out listRect))
            {
                tip.Hide(combo); lastIndex = -1; return;
            }

            if (cursor.X < listRect.Left || cursor.X >= listRect.Right ||
                cursor.Y < listRect.Top || cursor.Y >= listRect.Bottom)
            {
                tip.Hide(combo); lastIndex = -1; return;
            }

            int x = cursor.X - listRect.Left;
            int y = cursor.Y - listRect.Top;
            IntPtr lParam = (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
            int raw = SendMessage(info.hwndList, LB_ITEMFROMPOINT, IntPtr.Zero, lParam).ToInt32();
            int index = raw & 0xFFFF;
            bool outside = ((raw >> 16) & 0xFFFF) != 0;

            if (outside || index < 0 || index >= combo.Items.Count)
            {
                tip.Hide(combo); lastIndex = -1; return;
            }

            if (index != lastIndex)
            {
                lastIndex = index;
                object item = combo.Items[index];
                string fullText = item != null ? item.ToString() : "";
                if (!string.IsNullOrEmpty(fullText))
                    tip.Show(fullText, combo, Math.Max(0, combo.Width / 2), combo.Height + 4, 12000);
            }
        }
        catch
        {
            try { tip.Hide(combo); } catch { }
            lastIndex = -1;
        }
    }

    private string GetDataActivitySourceContext(int pid)
    {
        var parts = new List<string>();
        try
        {
            string network = GetDataActivityNetworkHostContext(pid);
            if (!string.IsNullOrEmpty(network))
                parts.Add(L("remote/site: ", "remoto/sitio: ") + network);
        }
        catch { }

        try
        {
            ProcessTarget pt = GetProcessTargetById(pid);
            if (pt != null && !string.IsNullOrEmpty(pt.RelatedInfo))
                parts.Add(pt.RelatedInfo);
        }
        catch { }

        return parts.Count > 0 ? string.Join(" — ", parts.ToArray()) :
            L("source/site context unavailable", "contexto de origen/sitio no disponible");
    }

    private string GetDataActivityDestinationContext(int pid)
    {
        var parts = new List<string>();
        try
        {
            string recentPath = GetDataActivityRecentLocalContext(pid);
            if (!string.IsNullOrEmpty(recentPath))
                parts.Add(L("recent local path: ", "ruta local reciente: ") + recentPath);
        }
        catch { }

        try
        {
            List<string> local = GetProcessTcpEndpoints(pid, false);
            if (local.Count > 0)
                parts.Add(L("local endpoint: ", "extremo local: ") + string.Join(", ", local.ToArray()));
        }
        catch { }

        if (parts.Count == 0)
        {
            try
            {
                ProcessTarget pt = GetProcessTargetById(pid);
                if (pt != null && !string.IsNullOrEmpty(pt.ProcessName))
                    parts.Add(L("process: ", "proceso: ") + pt.ProcessName + ".exe");
            }
            catch { }
        }

        return parts.Count > 0 ? string.Join(" — ", parts.ToArray()) :
            L("destination/path context unavailable", "contexto de destino/ruta no disponible");
    }

    private bool IsProcessFamilyRunningForName(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        try
        {
            Process[] matches = Process.GetProcessesByName(processName);
            bool found = matches != null && matches.Length > 0;
            if (matches != null)
                foreach (Process p in matches) { try { p.Dispose(); } catch { } }
            return found;
        }
        catch { return false; }
    }

    private bool TryGetProcessIoSnapshot(int pid, out ProcessIoSnapshot snapshot)
    {
        snapshot = new ProcessIoSnapshot();
        if (pid <= 0) return false;

        try
        {
            using (Process p = Process.GetProcessById(pid))
            {
                ProcessIoCounters c;
                if (!GetProcessIoCounters(p.Handle, out c)) return false;
                snapshot.ReadTransferCount = c.ReadTransferCount;
                snapshot.WriteTransferCount = c.WriteTransferCount;
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private HashSet<int> GetTemporaryDataActivityProcessIds()
    {
        var result = new HashSet<int>();

        switch (_temporaryDataActivityScope)
        {
            case TemporaryDataActivityScope.SelectedProcess:
                if (_temporaryProcessId > 0) result.Add(_temporaryProcessId);
                break;

            case TemporaryDataActivityScope.SelectedFamily:
                if (!string.IsNullOrEmpty(_temporaryProcessName))
                {
                    try
                    {
                        Process[] matches = Process.GetProcessesByName(_temporaryProcessName);
                        if (matches != null)
                        {
                            foreach (Process p in matches)
                            {
                                try { result.Add(p.Id); } catch { }
                                finally { try { p.Dispose(); } catch { } }
                            }
                        }
                    }
                    catch { }
                }
                break;

            case TemporaryDataActivityScope.SnapshotAll:
                foreach (int pid in _temporarySnapshotProcessIds)
                    result.Add(pid);
                break;

            case TemporaryDataActivityScope.FamilyAndSnapshot:
                if (!string.IsNullOrEmpty(_temporaryProcessName))
                {
                    try
                    {
                        Process[] matches = Process.GetProcessesByName(_temporaryProcessName);
                        if (matches != null)
                        {
                            foreach (Process p in matches)
                            {
                                try { result.Add(p.Id); } catch { }
                                finally { try { p.Dispose(); } catch { } }
                            }
                        }
                    }
                    catch { }
                }
                foreach (int pid in _temporarySnapshotProcessIds)
                    result.Add(pid);
                break;
        }

        return result;
    }

    private bool TryComputeTemporaryDataActivityRate(out double bytesPerSecond)
    {
        bytesPerSecond = 0;
        HashSet<int> currentPids = GetTemporaryDataActivityProcessIds();
        DateTime now = DateTime.UtcNow;

        if (_temporaryDataActivityLastSampleUtc == DateTime.MinValue)
        {
            _temporaryDataActivityLastSampleUtc = now;
            foreach (int pid in currentPids)
            {
                ProcessIoSnapshot baseline;
                if (TryGetProcessIoSnapshot(pid, out baseline))
                    _temporaryDataActivityPreviousIo[pid] = baseline;
            }
            return true;
        }

        double elapsed = (now - _temporaryDataActivityLastSampleUtc).TotalSeconds;
        if (elapsed <= 0.05) return true;
        _temporaryDataActivityLastSampleUtc = now;

        double deltaTotal = 0;
        int readableSamples = 0;
        foreach (int pid in currentPids)
        {
            ProcessIoSnapshot current;
            if (!TryGetProcessIoSnapshot(pid, out current))
                continue;
            readableSamples++;

            ProcessIoSnapshot previous;
            if (_temporaryDataActivityPreviousIo.TryGetValue(pid, out previous))
            {
                ulong deltaRead = current.ReadTransferCount >= previous.ReadTransferCount
                    ? current.ReadTransferCount - previous.ReadTransferCount : 0;
                ulong deltaWrite = current.WriteTransferCount >= previous.WriteTransferCount
                    ? current.WriteTransferCount - previous.WriteTransferCount : 0;

                switch (_temporaryDataActivityDirection)
                {
                    case TemporaryDataActivityDirection.Read:
                        deltaTotal += (double)deltaRead;
                        break;
                    case TemporaryDataActivityDirection.Write:
                        deltaTotal += (double)deltaWrite;
                        break;
                    case TemporaryDataActivityDirection.ReadWrite:
                    default:
                        deltaTotal += (double)deltaRead + (double)deltaWrite;
                        break;
                }
            }

            _temporaryDataActivityPreviousIo[pid] = current;
        }

        // Forget exited/stale PIDs so the dictionary cannot grow indefinitely.
        var stale = new List<int>();
        foreach (KeyValuePair<int, ProcessIoSnapshot> kv in _temporaryDataActivityPreviousIo)
            if (!currentPids.Contains(kv.Key)) stale.Add(kv.Key);
        foreach (int pid in stale) _temporaryDataActivityPreviousIo.Remove(pid);

        bytesPerSecond = deltaTotal / elapsed;
        return currentPids.Count == 0 || readableSamples > 0;
    }

    private bool IsTemporaryDataActivityActive()
    {
        double rate;
        bool valid = TryComputeTemporaryDataActivityRate(out rate);
        _transferExpired = TransferDeadlineExpired(valid, _temporaryDataActivityHasSeenActivity, _temporaryDuration.Elapsed, ref _transferUnreadableSince);
        return !_transferExpired && UpdateTransferPhase(valid, rate, DateTime.UtcNow);
    }

    private bool UpdateTransferPhase(bool valid, double rate, DateTime now)
    {
        if (!valid)
        {
            _transferPhase = TransferPhase.NoReading;
            // A missing reading is not evidence of inactivity.
            if (_temporaryDataActivityHasSeenActivity) _temporaryDataActivityLastActiveUtc = now;
            return true;
        }
        if (rate >= _temporaryDataActivityThresholdBytesPerSecond)
        {
            _transferPhase = TransferPhase.Active;
            _temporaryDataActivityHasSeenActivity = true;
            _temporaryDataActivityLastActiveUtc = now;
            return true;
        }
        if (!_temporaryDataActivityHasSeenActivity)
        {
            _transferPhase = TransferPhase.Waiting;
            return true;
        }
        _transferPhase = TransferPhase.Quiet;
        return (now - _temporaryDataActivityLastActiveUtc).TotalSeconds < _temporaryDataActivityQuietSeconds;
    }

    private string TransferPhaseText()
    {
        switch (_transferPhase)
        {
            case TransferPhase.Active: return L("Activity detected", "Actividad detectada");
            case TransferPhase.Quiet: return L("No activity; checking", "Sin actividad; comprobando");
            case TransferPhase.NoReading: return L("Reading unavailable", "Lectura no disponible");
            default: return L("Waiting for activity", "Esperando actividad");
        }
    }

private bool IsTemporaryProcessMonitorActive()
    {
        if (_temporaryTrigger == TemporaryAlwaysOnTrigger.DataActivity)
            return IsTemporaryDataActivityActive();

        switch (_temporaryProcessMonitorMode)
        {
            case TemporaryProcessMonitorMode.SnapshotSelected:
                return _temporaryProcessId > 0 && IsProcessRunning(_temporaryProcessId);

            case TemporaryProcessMonitorMode.SnapshotAll:
                // End when every process captured by the snapshot has finished.
                return !AreAllTemporarySnapshotProcessesFinished();

            case TemporaryProcessMonitorMode.SnapshotFamily:
                // Follow the executable family represented by the selected
                // snapshotted process. This is useful for multi-process browsers.
                return IsTemporaryProcessFamilyRunning();

            case TemporaryProcessMonitorMode.SnapshotFamilyAndAll:
                // Combined mode: keep active while either the executable family
                // still exists OR at least one snapshotted PID is still alive.
                // Therefore it ends only when BOTH have ended.
                return IsTemporaryProcessFamilyRunning() || AreAnyTemporarySnapshotProcessesRunning();

            case TemporaryProcessMonitorMode.ProcessFamily:
            default:
                return IsTemporaryProcessFamilyRunning();
        }
    }

    private bool IsTemporaryProcessFamilyRunning()
    {
        // Multi-process applications such as Chromium-based browsers can create
        // and destroy renderer/helper PIDs during a single user activity. The
        // temporary mode follows the selected executable/process family rather
        // than depending exclusively on one transient PID.
        if (_temporaryProcessId > 0 && IsProcessRunning(_temporaryProcessId))
        {
            _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
            return true;
        }

        if (string.IsNullOrEmpty(_temporaryProcessName))
            return false;

        try
        {
            Process[] matches = Process.GetProcessesByName(_temporaryProcessName);
            bool familyRunning = matches != null && matches.Length > 0;

            if (matches != null)
            {
                foreach (Process p in matches)
                {
                    try { p.Dispose(); } catch { }
                }
            }

            if (familyRunning)
            {
                _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
                return true;
            }

            if (_temporaryProcessFamilyMissingSinceUtc == DateTime.MinValue)
                _temporaryProcessFamilyMissingSinceUtc = DateTime.UtcNow;

            TimeSpan missingFor = DateTime.UtcNow - _temporaryProcessFamilyMissingSinceUtc;
            return missingFor.TotalMilliseconds < TemporaryProcessFamilyGraceMilliseconds;
        }
        catch
        {
            if (_temporaryProcessFamilyMissingSinceUtc == DateTime.MinValue)
                _temporaryProcessFamilyMissingSinceUtc = DateTime.UtcNow;

            TimeSpan missingFor = DateTime.UtcNow - _temporaryProcessFamilyMissingSinceUtc;
            return missingFor.TotalMilliseconds < TemporaryProcessFamilyGraceMilliseconds;
        }
    }

    private static bool WindowStillBelongsToProcess(IntPtr window, int processId)
    {
        if (window == IntPtr.Zero || processId <= 0 || !IsWindow(window)) return false;
        uint owner;
        return GetWindowThreadProcessId(window, out owner) != 0 && owner == (uint)processId;
    }
    private void CheckTemporaryAlwaysOnTrigger()
    {
        if (!_temporaryAlwaysOnActive)
        {
            if (_temporaryAlwaysOnTimer != null) _temporaryAlwaysOnTimer.Stop();
            return;
        }

        bool stillActive;
        if (_temporaryTrigger == TemporaryAlwaysOnTrigger.Duration)
            stillActive = _temporaryDuration.Elapsed < _temporaryDurationLimit;
        else if (_temporaryTrigger == TemporaryAlwaysOnTrigger.Window)
            stillActive = WindowStillBelongsToProcess(_temporaryWindowHandle, _temporaryProcessId);
        else
            stillActive = IsTemporaryProcessMonitorActive();

        if (stillActive) return;

        string returnGuid = _temporaryReturnGuid;
        TemporaryEndAction endAction = _temporaryEndAction;
        bool timedOut = _temporaryTrigger == TemporaryAlwaysOnTrigger.DataActivity && _transferExpired;
        ClearTemporaryAlwaysOnState();
        if (timedOut)
        {
            try
            {
                tray.ShowBalloonTip(3500, L("Keep-awake ended", "Termin\u00f3 la sesi\u00f3n temporal"),
                    L("Timed out waiting for activity or readings. The selected end action was not run.",
                      "Se agot\u00f3 la espera de actividad o lecturas. No se ejecut\u00f3 la acci\u00f3n final."), ToolTipIcon.Warning);
            }
            catch { }
            return;
        }

        switch (endAction)
        {
            case TemporaryEndAction.ReturnToSlot:
                bool switched = !string.IsNullOrEmpty(returnGuid) && TrySetActive(returnGuid);
                try
                {
                    tray.ShowBalloonTip(2500, L("Temporary Always On ended", "Terminó Siempre encendido temporal"),
                        switched
                            ? L("Power plan now active: ", "Plan de energ\u00eda ahora activo: ") + ReadPlanDisplayName(returnGuid)
                            : L("Windows could not switch to the selected power plan.", "Windows no pudo cambiar al plan de energ\u00eda elegido."),
                        switched ? ToolTipIcon.Info : ToolTipIcon.Warning);
                }
                catch { }
                break;

            case TemporaryEndAction.Lock:
                try { LockWorkStation(); } catch { }
                break;

            case TemporaryEndAction.Sleep:
                try { SetSuspendState(false, false, false); } catch { }
                break;

            case TemporaryEndAction.Hibernate:
                try { SetSuspendState(true, false, false); } catch { }
                break;

            case TemporaryEndAction.ShutDown:
                RunShutdownCommand(false);
                break;

            case TemporaryEndAction.Restart:
                RunShutdownCommand(true);
                break;

            case TemporaryEndAction.Nothing:
            default:
                try
                {
                    tray.ShowBalloonTip(2000, L("Temporary Always On ended", "Terminó Siempre encendido temporal"),
                        L("The trigger ended. No further action was taken.", "El activador terminó. No se realizó ninguna acción adicional."), ToolTipIcon.Info);
                }
                catch { }
                break;
        }
    }

    private void ClearTemporaryAlwaysOnState()
    {
        ReleaseTemporaryAwakeRequest();
        EndTemporaryScreenSaverSession();
        _temporaryDuration.Reset();
        _transferUnreadableSince = null;
        _transferExpired = false;
        _temporaryAlwaysOnActive = false;
        _temporaryWindowHandle = IntPtr.Zero;
        _temporaryProcessId = 0;
        _temporaryProcessName = "";
        _temporaryProcessMonitorMode = TemporaryProcessMonitorMode.ProcessFamily;
        _temporaryDataActivityDirection = TemporaryDataActivityDirection.ReadWrite;
        _temporaryDataActivityScope = TemporaryDataActivityScope.SelectedFamily;
        _temporaryDataActivityThresholdBytesPerSecond = 64 * 1024;
        _temporaryDataActivityQuietSeconds = 5;
        _temporaryDataActivityHasSeenActivity = false;
        _transferPhase = TransferPhase.Waiting;
        _temporaryDataActivityLastActiveUtc = DateTime.MinValue;
        _temporaryDataActivityLastSampleUtc = DateTime.MinValue;
        _temporaryDataActivityPreviousIo.Clear();
        _temporarySnapshotProcessIds.Clear();
        _temporaryProcessFamilyMissingSinceUtc = DateTime.MinValue;
        _temporaryReturnGuid = "";
        _temporaryReturnSlot = '\0';
        _temporaryEndAction = TemporaryEndAction.ReturnToSlot;
        _temporaryTriggerDescription = "";
        _temporaryDisplayOffEnabled = false;
        _temporaryDisplayOffDelayMinutes = 0;
        _temporaryDisplayOffTriggered = false;
        _temporaryDisplayOffDueLocal = DateTime.MinValue;
        _temporaryImmediateScreenSaverPending = false;
        _temporaryImmediateScreenSaverDueUtc = DateTime.MinValue;
        if (_temporaryAlwaysOnTimer != null) _temporaryAlwaysOnTimer.Stop();
        UpdateTrayIcon();
    }

    private void OnConfigureToggleCycle(object sender, EventArgs e)
    {
        CloseContextMenu();
        EnsureDefaultSlots();

        List<char> workingOrder = GetNormalizedCycleOrder();

        using (Form f = new Form())
        {
            f.Text = L("Configure Toggle Cycle", "Configurar ciclo de cambio");
            f.StartPosition = FormStartPosition.CenterScreen;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MinimizeBox = false;
            f.MaximizeBox = false;
            f.ShowInTaskbar = false;
            f.ClientSize = new Size(540, Math.Min(620, 230 + slots.Count * 34));

            Label info = new Label
            {
                Left = 12, Top = 12, Width = 492, Height = 50,
                Text = L(
                    "Choose which slots are included when you left-click the tray icon. Use Move Up / Move Down to set the cycling order.",
                    "Elige qué ranuras se incluyen al hacer clic izquierdo en el icono. Usa Subir / Bajar para establecer el orden del ciclo."),
                AutoSize = false
            };
            f.Controls.Add(info);

            CheckedListBox cycleList = new CheckedListBox
            {
                Left = 12, Top = 64, Width = 425, Height = f.ClientSize.Height - 126,
                CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle
            };
            f.Controls.Add(cycleList);

            foreach (char key in workingOrder)
            {
                SlotConfig sc;
                if (!slots.TryGetValue(key, out sc)) continue;

                string caption;
                if (IsStandardSlot(key))
                    caption = key + ": " + GetStandardIconName(key);
                else
                    caption = key + ": " + L("Custom Slot", "Ranura personalizada");

                string planName = FindPlanName(sc.Guid);
                if (!string.IsNullOrEmpty(sc.Guid)) caption += " — " + planName;
                else caption += " — " + L("unassigned", "sin asignar");

                int idx = cycleList.Items.Add(new CycleSlotItem(key, caption));
                cycleList.SetItemChecked(idx, sc.CycleEnabled);
            }

            // Give the reorder buttons enough width for their full labels in
            // both English and Spanish; the previous 76 px width clipped
            // "Move Down" on some Windows font/DPI combinations.
            Button moveUp = new Button
            { Text = L("Move Up", "Subir"), Left = 445, Top = 92, Width = 92, Height = 30 };
            Button moveDown = new Button
            { Text = L("Move Down", "Bajar"), Left = 445, Top = 128, Width = 92, Height = 30 };
            f.Controls.Add(moveUp);
            f.Controls.Add(moveDown);

            moveUp.Click += delegate
            {
                int idx = cycleList.SelectedIndex;
                if (idx <= 0) return;
                object item = cycleList.Items[idx];
                bool checkedState = cycleList.GetItemChecked(idx);
                cycleList.Items.RemoveAt(idx);
                cycleList.Items.Insert(idx - 1, item);
                cycleList.SetItemChecked(idx - 1, checkedState);
                cycleList.SelectedIndex = idx - 1;
            };

            moveDown.Click += delegate
            {
                int idx = cycleList.SelectedIndex;
                if (idx < 0 || idx >= cycleList.Items.Count - 1) return;
                object item = cycleList.Items[idx];
                bool checkedState = cycleList.GetItemChecked(idx);
                cycleList.Items.RemoveAt(idx);
                cycleList.Items.Insert(idx + 1, item);
                cycleList.SetItemChecked(idx + 1, checkedState);
                cycleList.SelectedIndex = idx + 1;
            };

            Button allAssigned = new Button
            { Text = L("All assigned", "Todas las asignadas"), Left = 12, Top = f.ClientSize.Height - 52, Width = 105, Height = 30 };
            allAssigned.Click += delegate
            {
                for (int i = 0; i < cycleList.Items.Count; i++)
                {
                    CycleSlotItem item = cycleList.Items[i] as CycleSlotItem;
                    SlotConfig sc;
                    bool assigned = item != null && slots.TryGetValue(item.Key, out sc) && !string.IsNullOrEmpty(sc.Guid);
                    cycleList.SetItemChecked(i, assigned);
                }
            };
            f.Controls.Add(allAssigned);

            Button clear = new Button
            { Text = L("Clear all", "Limpiar todas"), Left = 123, Top = f.ClientSize.Height - 52, Width = 90, Height = 30 };
            clear.Click += delegate
            {
                for (int i = 0; i < cycleList.Items.Count; i++) cycleList.SetItemChecked(i, false);
            };
            f.Controls.Add(clear);

            Button save = new Button
            { Text = L("Save", "Guardar"), Left = f.ClientSize.Width - 174, Top = f.ClientSize.Height - 52, Width = 75, Height = 30, DialogResult = DialogResult.OK };
            f.Controls.Add(save);

            Button cancel = new Button
            { Text = L("Cancel", "Cancelar"), Left = f.ClientSize.Width - 92, Top = f.ClientSize.Height - 52, Width = 80, Height = 30, DialogResult = DialogResult.Cancel };
            f.Controls.Add(cancel);

            f.AcceptButton = save;
            f.CancelButton = cancel;

            if (f.ShowDialog() == DialogResult.OK)
            {
                cycleOrder.Clear();
                for (int i = 0; i < cycleList.Items.Count; i++)
                {
                    CycleSlotItem item = cycleList.Items[i] as CycleSlotItem;
                    if (item == null) continue;
                    cycleOrder.Add(item.Key);

                    SlotConfig sc;
                    if (slots.TryGetValue(item.Key, out sc)) sc.CycleEnabled = cycleList.GetItemChecked(i);
                }
                SaveConfig();
            }
        }
    }

    private sealed class CycleSlotItem
    {
        public char Key;
        public string Caption;
        public CycleSlotItem(char key, string caption) { Key = key; Caption = caption; }
        public override string ToString() { return Caption; }
    }

    private List<char> GetNormalizedCycleOrder()
    {
        var result = new List<char>();
        var seen = new HashSet<char>();

        foreach (char key in cycleOrder)
            if (slots.ContainsKey(key) && seen.Add(key)) result.Add(key);

        foreach (KeyValuePair<char, SlotConfig> kv in slots)
            if (seen.Add(kv.Key)) result.Add(kv.Key);

        return result;
    }

    private void OnAddSlot(object sender, EventArgs e)
    {
        EnsureDefaultSlots();
        char next = GetNextSlotLetter();
        if (next == '\0')
        {
            tray.ShowBalloonTip(3000, L("Switch Power Plan", "Cambiar plan de energía"), L("No more slots available (A–Z).", "No hay más ranuras disponibles (A–Z)."), ToolTipIcon.Info);
            return;
        }

        slots[next] = new SlotConfig { Key = next };
        CloseContextMenu();
        PromptIconsForSlot(next);
        SaveConfig();
        RebuildMenu();
        UpdateTrayIcon();
    }

    private char GetNextSlotLetter()
    {
        for (char c = 'A'; c <= 'Z'; c++) if (!slots.ContainsKey(c)) return c;
        return '\0';
    }

    private ToolStripMenuItem BuildAssignSubmenuDynamic(char slotKey)
    {
        var sub = new ToolStripMenuItem(SlotMenuTitle(slotKey));
        sub.DropDownOpening += delegate
        {
            DisposeMenuItems(sub);
            EnsurePlanList();
            foreach (Plan p in plans)
            {
                var item = new ToolStripMenuItem(p.Name + (p.IsActive ? "  (" + L("Active", "Activo") + ")" : ""), null, OnAssignClickDynamic)
                {
                    Tag = new AssignTagDynamic(slotKey, p.Guid),
                    Enabled = !IsPlanAssignedToAnotherSlot(slotKey, p.Guid)
                };

                SlotConfig sc;
                if (slots.TryGetValue(slotKey, out sc) && string.Equals(sc.Guid, p.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    // The plan currently assigned to this slot remains selectable
                    // and checked; only plans assigned to OTHER slots are disabled.
                    item.Enabled = true;
                    item.Checked = true;
                }

                sub.DropDownItems.Add(item);
            }
            sub.DropDownItems.Add(new ToolStripSeparator());

            if (IsStandardSlot(slotKey))
            {
                sub.DropDownItems.Add(new ToolStripMenuItem(L("Icon: ", "Icono: ") + GetStandardIconName(slotKey)) { Enabled = false });
            }
            else
            {
                sub.DropDownItems.Add(new ToolStripMenuItem(L("Set icon(s) (Light / Dark / Both)…", "Configurar icono(s) (Claro / Oscuro / Ambos)…"), null, (s, e) => { CloseContextMenu(); PromptIconsForSlot(slotKey); SaveConfig(); UpdateTrayIcon(); }));
            }

            sub.DropDownItems.Add(new ToolStripMenuItem(L("Clear this slot", "Limpiar esta ranura"), null, (s, e) => { if (!slots.ContainsKey(slotKey)) slots[slotKey] = new SlotConfig { Key = slotKey }; slots[slotKey].Guid = ""; SaveConfig(); UpdateTrayIcon(); }));
            if (slotKey > 'F' && !IsStandardSlot(slotKey)) sub.DropDownItems.Add(new ToolStripMenuItem(L("Remove this slot", "Eliminar esta ranura"), null, (s, e) => { slots.Remove(slotKey); SaveConfig(); CloseContextMenu(); RebuildMenu(); UpdateTrayIcon(); }));
        };
        WireNoCloseOnItemClick(sub.DropDown);
        return sub;
    }

    private enum IconSetupMode { Cancel, LightOnly, DarkOnly, Both }

    private IconSetupMode PromptIconSetupMode()
    {
        using (var form = new Form())
        {
            form.Text = L("Configure custom icons", "Configurar iconos personalizados");
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.MinimizeBox = false;
            form.MaximizeBox = false;
            form.ShowInTaskbar = false;
            form.ClientSize = new Size(390, 235);

            var label = new Label
            {
                Left = 14,
                Top = 14,
                Width = 360,
                Height = 48,
                Text = L("Choose which icon variants you want to configure.\r\nOnly the selected variants will change; the other icon is kept.",
                          "Elige qué variantes de icono quieres configurar.\r\nSolo se guardarán las variantes seleccionadas; no se invierten colores automáticamente.")
            };

            var light = new RadioButton
            {
                Left = 18,
                Top = 76,
                Width = 340,
                Height = 28,
                Text = L("Light icon only", "Solo icono claro")
            };

            var dark = new RadioButton
            {
                Left = 18,
                Top = 108,
                Width = 340,
                Height = 28,
                Text = L("Dark icon only", "Solo icono oscuro")
            };

            var both = new RadioButton
            {
                Left = 18,
                Top = 140,
                Width = 340,
                Height = 28,
                Text = L("Both Light and Dark icons", "Ambos iconos: Claro y Oscuro"),
                Checked = true
            };

            var ok = new Button
            {
                Text = L("OK", "Aceptar"),
                DialogResult = DialogResult.OK,
                Left = 214,
                Top = 190,
                Width = 78,
                Height = 28
            };

            var cancel = new Button
            {
                Text = L("Cancel", "Cancelar"),
                DialogResult = DialogResult.Cancel,
                Left = 300,
                Top = 190,
                Width = 78,
                Height = 28
            };

            form.Controls.Add(label);
            form.Controls.Add(light);
            form.Controls.Add(dark);
            form.Controls.Add(both);
            form.Controls.Add(ok);
            form.Controls.Add(cancel);
            form.AcceptButton = ok;
            form.CancelButton = cancel;

            if (form.ShowDialog() != DialogResult.OK) return IconSetupMode.Cancel;
            if (light.Checked) return IconSetupMode.LightOnly;
            if (dark.Checked) return IconSetupMode.DarkOnly;
            return IconSetupMode.Both;
        }
    }

    private void PromptIconsForSlot(char slotKey)
    {
        if (IsStandardSlot(slotKey)) return;
        EnsureDefaultSlots();
        if (!slots.ContainsKey(slotKey)) slots[slotKey] = new SlotConfig { Key = slotKey };

        IconSetupMode mode = PromptIconSetupMode();
        if (mode == IconSetupMode.Cancel) return;

        SlotConfig current = slots[slotKey];
        string lightPath = current.LightIconPath;
        string darkPath = current.DarkIconPath;

        if (mode == IconSetupMode.LightOnly)
        {
            string picked = PickIconFile(L("Pick the LIGHT icon (.ico or .png)", "Elige el icono CLARO (.ico o .png)"));
            if (string.IsNullOrEmpty(picked)) return;
            if (LoadIconFromFileCached(picked,32) == null) return;
            lightPath = picked;
        }
        else if (mode == IconSetupMode.DarkOnly)
        {
            string picked = PickIconFile(L("Pick the DARK icon (.ico or .png)", "Elige el icono OSCURO (.ico o .png)"));
            if (string.IsNullOrEmpty(picked)) return;
            if (LoadIconFromFileCached(picked,32) == null) return;
            darkPath = picked;
        }
        else
        {
            string pickedLight = PickIconFile(L("Pick the LIGHT icon (.ico or .png)", "Elige el icono CLARO (.ico o .png)"));
            if (string.IsNullOrEmpty(pickedLight)) return;

            string pickedDark = PickIconFile(L("Pick the DARK icon (.ico or .png)", "Elige el icono OSCURO (.ico o .png)"));
            if (string.IsNullOrEmpty(pickedDark)) return;

            if (LoadIconFromFileCached(pickedLight,32) == null || LoadIconFromFileCached(pickedDark,32) == null) return;
            lightPath = pickedLight;
            darkPath = pickedDark;
        }

        current.LightIconPath = lightPath;
        current.DarkIconPath = darkPath;
        slots[slotKey] = current;
    }

    private string PickIconFile(string title)
    {
        using (var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = "Icon/image files (*.ico;*.png)|*.ico;*.png|Icon files (*.ico)|*.ico|PNG images (*.png)|*.png",
            CheckFileExists = true,
            Multiselect = false
        })
            return (dlg.ShowDialog() == DialogResult.OK) ? dlg.FileName : "";
    }

    private ToolStripMenuItem BuildThemeMenu()
    {
        var sub = new ToolStripMenuItem(L("Icon contrast", "Contraste de iconos"));
        sub.DropDownOpening += delegate
        {
            DisposeMenuItems(sub);
            var iAuto = new ToolStripMenuItem(L("Auto (match system, high contrast)", "Auto (según sistema, alto contraste)"), null, OnThemeAuto) { Checked = (iconSetPref == IconSet.Auto) };
            var iLight = new ToolStripMenuItem(L("Use Light icons", "Usar iconos claros"), null, OnThemeLight) { Checked = (iconSetPref == IconSet.Light) };
            var iDark = new ToolStripMenuItem(L("Use Dark icons", "Usar iconos oscuros"), null, OnThemeDark) { Checked = (iconSetPref == IconSet.Dark) };
            sub.DropDownItems.Add(iAuto); sub.DropDownItems.Add(iLight); sub.DropDownItems.Add(iDark);
        };
        WireNoCloseOnItemClick(sub.DropDown);
        return sub;
    }

    private ToolStripMenuItem BuildSwitchToSubmenu()
    {
        var sub = new ToolStripMenuItem(L("Switch to…", "Cambiar a…"));
        sub.DropDownOpening += delegate
        {
            DisposeMenuItems(sub);
            EnsureDefaultSlots(); EnsurePlanList();
            int count = 0;
            foreach (var kv in slots)
            {
                if (!IsListedPlan(kv.Value.Guid)) continue;
                var item = new ToolStripMenuItem(kv.Value.Key + ": " + FindPlanName(kv.Value.Guid), null, OnSwitchToClick) { Tag = kv.Value.Guid };
                item.Checked = plans.Exists(p => p.IsActive && string.Equals(p.Guid, kv.Value.Guid, StringComparison.OrdinalIgnoreCase));
                sub.DropDownItems.Add(item); count++;
            }
            if (count == 0) sub.DropDownItems.Add(L("(no slots assigned)", "(sin ranuras asignadas)"));
        };
        WireNoCloseOnItemClick(sub.DropDown);
        return sub;
    }

    private ToolStripMenuItem BuildCustomizeButtonsMenu()
    {
        var root = new ToolStripMenuItem(L("Customize (Buttons && Lid)", "Personalizar (Botones y tapa)"));
        root.DropDownOpening += delegate
        {
            DisposeMenuItems(root); EnsurePlanList();
            foreach (Plan p in plans)
            {
                var planItem = new ToolStripMenuItem(p.Name + (p.IsActive ? "  (" + L("Active", "Activo") + ")" : "")) { Tag = p.Guid };
                Guid scheme = Guid.Parse(p.Guid);
                planItem.DropDownItems.Add(BuildSettingMenu(L("Power button", "Botón de encendido"), scheme, SET_PBUTTON));
                planItem.DropDownItems.Add(BuildSettingMenu(L("Sleep button", "Botón de suspensión"), scheme, SET_SBUTTON));
                planItem.DropDownItems.Add(BuildSettingMenu(L("Closing lid", "Cerrar tapa"), scheme, SET_LID));
                WireNoCloseOnItemClick(planItem.DropDown); root.DropDownItems.Add(planItem);
            }
            if (root.DropDownItems.Count == 0) root.DropDownItems.Add(L("(no power plans found)", "(no se encontraron planes de energía)"));
        };
        WireNoCloseOnItemClick(root.DropDown);
        return root;
    }

    private ToolStripMenuItem BuildSettingMenu(string caption, Guid scheme, Guid setting)
    {
        var settingItem = new ToolStripMenuItem(caption);
        settingItem.DropDownOpening += delegate
        {
            DisposeMenuItems(settingItem);
            var acMenu = new ToolStripMenuItem(L("On AC", "Con corriente")); AddActionChoiceItems(acMenu, scheme, setting, true); WireNoCloseOnItemClick(acMenu.DropDown); settingItem.DropDownItems.Add(acMenu);
            var dcMenu = new ToolStripMenuItem(L("On battery", "Con batería")); AddActionChoiceItems(dcMenu, scheme, setting, false); WireNoCloseOnItemClick(dcMenu.DropDown); settingItem.DropDownItems.Add(dcMenu);
        };
        WireNoCloseOnItemClick(settingItem.DropDown);
        return settingItem;
    }

    private void AddActionChoiceItems(ToolStripMenuItem parent, Guid scheme, Guid setting, bool ac)
    {
        DisposeMenuItems(parent);
        uint current = ReadAction(scheme, setting, ac);
        if (current == uint.MaxValue) { AddUnavailableSetting(parent); return; }
        Action<uint> add = delegate (uint val)
        {
            var mi = new ToolStripMenuItem(ActionName(val)) { Checked = (current == val) };
            mi.Click += delegate { if (!WriteAction(scheme, setting, ac, val)) return; foreach (ToolStripItem tsi in parent.DropDownItems) { ToolStripMenuItem tmi = tsi as ToolStripMenuItem; if (tmi != null) tmi.Checked = (tmi == mi); } };
            parent.DropDownItems.Add(mi);
        };
        add((uint)ButtonLidAction.DoNothing); add((uint)ButtonLidAction.Sleep); add((uint)ButtonLidAction.Hibernate); add((uint)ButtonLidAction.Shutdown);
    }

    private static uint ReadAction(Guid scheme, Guid setting, bool ac)
    {
        try
        {
            uint v; Guid sub = SUB_BUTTONS, set = setting;
            if (ac) { if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out v) == 0) return v; }
            else { if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out v) == 0) return v; }
        }
        catch { }
        return uint.MaxValue;
    }

    private bool WriteAction(Guid scheme, Guid setting, bool ac, uint value)
    {
        return TryWritePowerSetting(scheme, SUB_BUTTONS, setting, ac, value);
    }

    private string ActionName(uint v)
    {
        switch ((ButtonLidAction)v)
        {
            case ButtonLidAction.DoNothing: return L("Do nothing", "No hacer nada");
            case ButtonLidAction.Sleep: return L("Sleep", "Suspender");
            case ButtonLidAction.Hibernate: return L("Hibernate", "Hibernar");
            case ButtonLidAction.Shutdown: return L("Shut down", "Apagar");
            default: return v.ToString();
        }
    }

    private ToolStripMenuItem BuildCustomizeDisplaySleepMenu()
    {
        var root = new ToolStripMenuItem(L("Customize (Display && Sleep)", "Personalizar (Pantalla y suspensión)"));
        root.DropDownOpening += delegate
        {
            DisposeMenuItems(root); EnsurePlanList();
            foreach (Plan p in plans)
            {
                var planItem = new ToolStripMenuItem(p.Name + (p.IsActive ? "  (" + L("Active", "Activo") + ")" : "")) { Tag = p.Guid };
                Guid scheme = Guid.Parse(p.Guid);
                planItem.DropDownItems.Add(BuildTimeoutMenu(L("Display off timeout", "Tiempo para apagar pantalla"), scheme, SUB_VIDEO, SET_VIDEOIDLE));
                planItem.DropDownItems.Add(BuildTimeoutMenu(L("Console lock display off timeout", "Tiempo de pantalla al bloquear"), scheme, SUB_VIDEO, SET_VIDEOCONLOCK));
                planItem.DropDownItems.Add(new ToolStripSeparator());
                planItem.DropDownItems.Add(BuildTimeoutMenu(L("Sleep after", "Suspender después de"), scheme, SUB_SLEEP, SET_SLEEPIDLE));
                planItem.DropDownItems.Add(BuildTimeoutMenu(L("Hibernate after", "Hibernar después de"), scheme, SUB_SLEEP, SET_HIBERNATEIDLE));
                planItem.DropDownItems.Add(BuildTimeoutMenu(L("Unattended sleep timeout", "Tiempo de suspensión desatendida"), scheme, SUB_SLEEP, SET_UNATTENDSLEEP));
                WireNoCloseOnItemClick(planItem.DropDown); root.DropDownItems.Add(planItem);
            }
            if (root.DropDownItems.Count == 0) root.DropDownItems.Add(L("(no power plans found)", "(no se encontraron planes de energía)"));
        };
        WireNoCloseOnItemClick(root.DropDown);
        return root;
    }

    private ToolStripMenuItem BuildTimeoutMenu(string caption, Guid scheme, Guid subgroup, Guid setting)
    {
        var settingItem = new ToolStripMenuItem(caption);
        settingItem.DropDownOpening += delegate
        {
            DisposeMenuItems(settingItem);
            var acMenu = new ToolStripMenuItem(L("On AC", "Con corriente")); AddTimeoutChoiceItems(acMenu, scheme, subgroup, setting, true); WireNoCloseOnItemClick(acMenu.DropDown); settingItem.DropDownItems.Add(acMenu);
            var dcMenu = new ToolStripMenuItem(L("On battery", "Con batería")); AddTimeoutChoiceItems(dcMenu, scheme, subgroup, setting, false); WireNoCloseOnItemClick(dcMenu.DropDown); settingItem.DropDownItems.Add(dcMenu);
        };
        WireNoCloseOnItemClick(settingItem.DropDown);
        return settingItem;
    }

    private void AddTimeoutChoiceItems(ToolStripMenuItem parent, Guid scheme, Guid subgroup, Guid setting, bool ac)
    {
        DisposeMenuItems(parent);
        uint current = ReadTimeoutSeconds(scheme, subgroup, setting, ac);
        if (current == uint.MaxValue) { AddUnavailableSetting(parent); return; }
        int[] mins = { 0, 1, 2, 3, 5, 10, 15, 20, 30, 60, 120 };

        foreach (int m in mins)
        {
            uint secs = (uint)(m * 60);
            string label = m == 0 ? L("Never", "Nunca") : (m < 60 ? m + " " + L("min", "min") : (m / 60 == 1 ? "1 " + L("hour", "hora") : m / 60 + " " + L("hours", "horas")));
            var mi = new ToolStripMenuItem(label) { Tag = secs, Checked = (current == secs) };
            mi.Click += delegate { if (!WriteTimeoutSeconds(scheme, subgroup, setting, ac, secs)) return; foreach (ToolStripItem tsi in parent.DropDownItems) { ToolStripMenuItem tmi = tsi as ToolStripMenuItem; if (tmi != null && tmi.Tag is uint) tmi.Checked = ((uint)tmi.Tag == secs); } };
            parent.DropDownItems.Add(mi);
        }

        parent.DropDownItems.Add(new ToolStripSeparator());
        var customItem = new ToolStripMenuItem(L("Custom…", "Personalizado…"));
        customItem.Click += delegate
        {
            CloseContextMenu();
            uint newSeconds = PromptCustomTimeoutSeconds(current);
            if (newSeconds == current) return;
            if (!WriteTimeoutSeconds(scheme, subgroup, setting, ac, newSeconds)) return;
            foreach (ToolStripItem tsi in parent.DropDownItems) { ToolStripMenuItem tmi = tsi as ToolStripMenuItem; if (tmi != null && tmi.Tag is uint) tmi.Checked = ((uint)tmi.Tag == newSeconds); }
        };
        parent.DropDownItems.Add(customItem);
    }

    private static uint ReadTimeoutSeconds(Guid scheme, Guid subgroup, Guid setting, bool ac)
    {
        try
        {
            uint v; Guid sub = subgroup, set = setting;
            if (ac) { if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out v) == 0) return v; }
            else { if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out v) == 0) return v; }
        }
        catch { }
        return uint.MaxValue;
    }

    private bool WriteTimeoutSeconds(Guid scheme, Guid subgroup, Guid setting, bool ac, uint seconds)
    {
        return TryWritePowerSetting(scheme, subgroup, setting, ac, seconds);
    }

    private uint PromptCustomTimeoutSeconds(uint currentSeconds)
    {
        uint currentMinutes = currentSeconds / 60;
        using (Form f = new Form { Text = L("Custom timeout", "Tiempo personalizado"), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen, MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(320, 130) })
        {
            TextBox tb = new TextBox { Left = 12, Top = 35, Width = 100, Text = currentMinutes.ToString() };
            Button ok = new Button { Text = "OK", Left = 90, Top = 75, Width = 80, DialogResult = DialogResult.None };
            ok.Click += delegate { uint dummy; if (!TryParseTimeoutMinutes(tb.Text, out dummy)) { MessageBox.Show(f, L("Invalid number.", "Número inválido.")); return; } f.DialogResult = DialogResult.OK; f.Close(); };
            f.Controls.Add(new Label { Left = 9, Top = 9, Width = 300, Text = L("Enter minutes (0 = Never):", "Ingresa minutos (0 = Nunca):") }); f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(new Button { Text = L("Cancel", "Cancelar"), Left = 180, Top = 75, Width = 80, DialogResult = DialogResult.Cancel });
            f.AcceptButton = ok;
            f.CancelButton = f.Controls[f.Controls.Count - 1] as Button;
            uint seconds;
            return f.ShowDialog() == DialogResult.OK && TryParseTimeoutMinutes(tb.Text, out seconds) ? seconds : currentSeconds;
        }
    }

    private void ToggleToNextAssigned()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            EnsureDefaultSlots(); EnsurePlanList();
            List<string> cycle = new List<string>();
            foreach (char key in GetNormalizedCycleOrder())
            {
                SlotConfig sc;
                if (slots.TryGetValue(key, out sc) && sc.CycleEnabled && IsListedPlan(sc.Guid))
                    cycle.Add(sc.Guid);
            }

            if (cycle.Count == 0)
            {
                tray.ShowBalloonTip(3000,
                    L("Switch Power Plan", "Cambiar plan de energía"),
                    L("Select at least one available assigned slot in ‘Configure Toggle Cycle…’.", "Selecciona al menos una ranura asignada en ‘Configurar ciclo de cambio…’.") ,
                    ToolTipIcon.Warning);
                return;
            }

            string current = GetActiveSchemeGuid();
            int idx = cycle.FindIndex(g => string.Equals(g, current, StringComparison.OrdinalIgnoreCase));
            string target = (idx >= 0 && idx + 1 < cycle.Count) ? cycle[idx + 1] : cycle[0];
            if (!TrySetActive(target))
                ShowChangeError(L("Windows did not switch to the next plan.", "Windows no cambi\u00f3 al siguiente plan."));
        }
        catch (Exception ex) { tray.ShowBalloonTip(3000, L("Toggle error", "Error al cambiar"), ex.Message, ToolTipIcon.Error); }
        finally { _busy = false; }
    }

    private string _installedEnergyGuid = MANAGED_ENERGY_SAVING.ToString();
    private string _installedNightGuid = MANAGED_MOON.ToString();

    private bool IsEnergySavingGuid(string guid)
    {
        return string.Equals(
            guid,
            _installedEnergyGuid,
            StringComparison.OrdinalIgnoreCase);
    }

    private bool IsNightGuid(string guid)
    {
        return string.Equals(
            guid,
            _installedNightGuid,
            StringComparison.OrdinalIgnoreCase);
    }

    private bool SaveCurrentUserPowerModes()
    {
        Guid ac, dc;
        uint rcAc = PowerGetUserConfiguredACPowerMode(out ac);
        uint rcDc = PowerGetUserConfiguredDCPowerMode(out dc);

        if (rcAc != 0 || rcDc != 0)
            return false;

        _savedAcPowerMode = ac;
        _savedDcPowerMode = dc;
        _savedPowerModesForEnergyMode = true;
        return true;
    }

    private bool SetBestEfficiencyPowerMode()
    {
        Guid best = POWER_MODE_BEST_EFFICIENCY;
        uint rcAc = PowerSetUserConfiguredACPowerMode(ref best);
        uint rcDc = PowerSetUserConfiguredDCPowerMode(ref best);

        try
        {
            if (rcAc != 0 || rcDc != 0)
            {
                File.AppendAllText(
                    LogPath,
                    DateTime.Now.ToString("s") +
                    "  EnergySaving Power Mode set failed: AC=" + rcAc +
                    " DC=" + rcDc + Environment.NewLine);
                return false;
            }
        }
        catch { }

        return true;
    }

    private void RestorePreviousUserPowerModes()
    {
        if (!_savedPowerModesForEnergyMode)
        {
            // No captured state (for example after a restart while F was active).
            // Restore the normal Windows Balanced mode rather than leaving an
            // old Best Efficiency overlay behind.
            Guid balanced = POWER_MODE_BALANCED;
            try { PowerSetUserConfiguredACPowerMode(ref balanced); } catch { }
            try { PowerSetUserConfiguredDCPowerMode(ref balanced); } catch { }
            return;
        }

        Guid ac = _savedAcPowerMode;
        Guid dc = _savedDcPowerMode;

        try { PowerSetUserConfiguredACPowerMode(ref ac); } catch { }
        try { PowerSetUserConfiguredDCPowerMode(ref dc); } catch { }

        _savedPowerModesForEnergyMode = false;
    }

    private bool IsEnergySaverPolicyEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Policies\Microsoft\Power\EnergySaver", false))
            {
                if (key == null) return false;

                object value = key.GetValue("EnableEnergySaver", null);
                if (value == null) return false;

                return Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    private bool RunElevatedEnergyPolicy(bool enable)
    {
        if (Program.IsRunningElevated())
        {
            try
            {
                return Program.ApplyEnergySaverPolicyAsElevated(enable) == 0;
            }
            catch
            {
                return false;
            }
        }

        try
        {
            string verb = enable ? "enable" : "disable";

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                Arguments = "/elevated-energy-policy " + verb,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Application.StartupPath
            };

            // UAC happens in the elevated child. Do not wait here: the tray
            // process must remain responsive while Windows refreshes policy.
            Process.Start(psi);
            return true;
        }
        catch
        {
            // UAC canceled or elevation failed.
            return false;
        }
    }

    private bool WaitForEnergySaverPolicyState(bool enabled, int timeoutMs)
    {
        int started = Environment.TickCount;

        while (Environment.TickCount - started < timeoutMs)
        {
            if (IsEnergySaverPolicyEnabled() == enabled)
                return true;

            Thread.Sleep(100);
        }

        return IsEnergySaverPolicyEnabled() == enabled;
    }

    private void ApplyPendingEnergySaverPolicy(bool enable)
    {
        if (!RunElevatedEnergyPolicy(enable))
        {
            LogSpecialIntegration(
                "EnergySaver",
                "UAC/elevated helper could not be started.");
        }
    }

    private void HandleNightLightForPlan(string guid)
    {
        bool isNight = IsNightGuid(guid ?? "");

        try
        {
            // Night Light is deliberately handled synchronously immediately
            // after the power scheme is activated. This keeps it independent
            // of the slower Energy Saver policy refresh.
            if (isNight)
            {
                bool nightOn;
                if (TryGetNightLightEnabled(out nightOn) && !nightOn)
                {
                    if (TrySetNightLight(true))
                    {
                        _nightLightEnabledByApp = true;
                        try { SaveConfig(); } catch { }
                    }
                }
            }
            else if (_nightLightEnabledByApp)
            {
                if (TrySetNightLight(false))
                {
                    _nightLightEnabledByApp = false;
                    try { SaveConfig(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            LogSpecialIntegration("NightLightTransition", ex.Message);
        }
    }

    private void QueueSpecialModeReconcile()
    {
        if (_temporaryAlwaysOnActive || _blockLaunch || Environment.HasShutdownStarted) return;
        lock (_specialModeLock)
        {
            _specialModeRequestPending = true;
            if (_specialModeWorkerRunning)
                return;

            _specialModeWorkerRunning = true;
        }

        ThreadPool.QueueUserWorkItem(delegate { SpecialModeWorker(); });
    }

    private void SpecialModeWorker()
    {
        try
        {
            while (true)
            {
                string guid;

                lock (_specialModeLock)
                {
                    if (!_specialModeRequestPending)
                    {
                        return;
                    }

                    _specialModeRequestPending = false;
                    guid = activeGuid ?? "";
                }

                lock (_specialModeLock)
                {
                if (_temporaryAlwaysOnActive) continue;
                guid = GetActiveSchemeGuid(); // Ignore obsolete queued plan changes.
                if (string.IsNullOrEmpty(guid)) continue;
                if (!string.Equals(_energyReconcilePlanGuid, guid, StringComparison.OrdinalIgnoreCase))
                { _energyPolicyPending = null; _energyReconcilePlanGuid = guid; }
                bool isEnergySaving = IsEnergySavingGuid(guid);

                if (isEnergySaving)
                {
                    if (!_savedPowerModesForEnergyMode)
                        SaveCurrentUserPowerModes();

                    Guid currentAc, currentDc;
                    if (PowerGetUserConfiguredACPowerMode(out currentAc) != 0 ||
                        PowerGetUserConfiguredDCPowerMode(out currentDc) != 0 ||
                        currentAc != POWER_MODE_BEST_EFFICIENCY || currentDc != POWER_MODE_BEST_EFFICIENCY)
                        SetBestEfficiencyPowerMode();

                    if (!IsEnergySaverPolicyEnabled() && !IsWindowsEnergySaverOn())
                        RequestEnergyPolicyOnce(true);
                }
                else
                {
                    if (IsEnergySaverPolicyEnabled())
                        RequestEnergyPolicyOnce(false);

                    if (_savedPowerModesForEnergyMode)
                        RestorePreviousUserPowerModes();
                }

                }

                // The policy operation is intentionally non-blocking now. If
                // the user clicked another mode while it was being dispatched,
                // immediately reconcile to the newest active plan.
                lock (_specialModeLock)
                {
                    if (!_specialModeRequestPending)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogSpecialIntegration("SpecialModeWorker", ex.Message);
        }
        finally
        {
            bool restart = false;

            lock (_specialModeLock)
            {
                _specialModeWorkerRunning = false;
                if (_specialModeRequestPending)
                {
                    _specialModeWorkerRunning = true;
                    restart = true;
                }
            }

            if (restart)
                ThreadPool.QueueUserWorkItem(delegate { SpecialModeWorker(); });
        }
    }

    private const string NIGHTLIGHT_KEY_PATH =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

    private bool TryGetNightLightEnabled(out bool enabled)
    {
        enabled = false;

        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(NIGHTLIGHT_KEY_PATH, false))
            {
                if (key == null) return false;

                byte[] data = key.GetValue("Data", null) as byte[];
                if (data == null || data.Length < 19) return false;

                if (data.Length == 43 && data[18] == 0x15)
                {
                    enabled = true;
                    return true;
                }

                if (data.Length == 41 && data[18] == 0x13)
                {
                    enabled = false;
                    return true;
                }

                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private bool TrySetNightLight(bool enable)
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(NIGHTLIGHT_KEY_PATH, true))
            {
                if (key == null)
                {
                    LogSpecialIntegration("NightLight", "CloudStore key not found.");
                    return false;
                }

                byte[] data = key.GetValue("Data", null) as byte[];
                if (data == null)
                {
                    LogSpecialIntegration("NightLight", "CloudStore Data value not found.");
                    return false;
                }

                bool currentlyEnabled;
                if (data.Length == 43 && data[18] == 0x15)
                    currentlyEnabled = true;
                else if (data.Length == 41 && data[18] == 0x13)
                    currentlyEnabled = false;
                else
                {
                    LogSpecialIntegration(
                        "NightLight",
                        "Unexpected CloudStore state: length=" + data.Length +
                        ", byte18=0x" + (data.Length > 18 ? data[18].ToString("X2") : "??"));
                    return false;
                }

                if (currentlyEnabled == enable)
                    return true;

                byte[] newData;

                if (enable)
                {
                    // Exact OFF -> ON transformation proven by the successful
                    // PowerShell test on this Windows 11 installation.
                    newData = new byte[43];

                    Array.Copy(data, 0, newData, 0, 22);
                    Array.Copy(data, 23, newData, 25, 18);

                    newData[18] = 0x15;
                    newData[23] = 0x10;
                    newData[24] = 0x00;

                    // Same sequence-byte increment used in the PowerShell test.
                    for (int i = 10; i < 15; i++)
                    {
                        if (newData[i] != 0xFF)
                        {
                            newData[i]++;
                            break;
                        }
                    }
                }
                else
                {
                    // Exact ON -> OFF counterpart matching the reverse branch
                    // of the proven PowerShell toggle format.
                    newData = new byte[41];

                    Array.Copy(data, 0, newData, 0, 22);
                    Array.Copy(data, 25, newData, 23, 16);

                    newData[18] = 0x13;

                    // CloudStore sequence-byte update.
                    for (int i = 10; i < 15; i++)
                    {
                        if (newData[i] != 0xFF)
                        {
                            newData[i]++;
                            break;
                        }
                    }
                }

                key.SetValue("Data", newData, RegistryValueKind.Binary);
            }

            NotifyUserProfileSettingsChanged();
            return true;
        }
        catch (Exception ex)
        {
            LogSpecialIntegration("NightLight", ex.Message);
            return false;
        }
    }

    private static void NotifyUserProfileSettingsChanged()
    {
        try
        {
            UIntPtr result;
            SendMessageTimeout(
                new IntPtr(0xffff),
                0x001A,
                UIntPtr.Zero,
                IntPtr.Zero,
                0x0002,
                1000,
                out result);
        }
        catch { }
    }

    private static void LogSpecialIntegration(string where, string message)
    {
        try
        {
            File.AppendAllText(
                LogPath,
                DateTime.Now.ToString("s") + "  " + where + ": " +
                (message ?? "(none)") + Environment.NewLine);
        }
        catch { }
    }

    private bool TrySetActive(string guid)
    {
        return TrySetActiveInternal(guid, false);
    }

    private bool IsAlwaysOnGuid(string guid)
    {
        return string.Equals(guid, MANAGED_ALWAYS_ON.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private bool TrySetActiveInternal(string guid, bool keepTemporaryAlwaysOn)
    {
        Guid g;
        if (!Guid.TryParse(guid, out g) || _blockLaunch || Environment.HasShutdownStarted) return false;

        // A manual power-plan change cancels an active temporary mode without
        // first returning to the old fallback slot. The user explicitly chose
        // the new target, so go directly there.
        if (string.Equals(GetActiveSchemeGuid(), guid, StringComparison.OrdinalIgnoreCase))
        {
            if (_temporaryAlwaysOnActive && !keepTemporaryAlwaysOn) ClearTemporaryAlwaysOnState();
            RefreshPlansAndIcon();
            return true;
        }

        bool activated = false;
        {
            try
            {
                activated = (PowerSetActiveScheme(IntPtr.Zero, ref g) == 0);
            }
            catch { }

            // Fall back to powercfg when the native API rejects a scheme.
            // This is especially useful for the temporary Always On feature
            // when a test build has encountered a stale/reprovisioned scheme.
            if (!activated)
                activated = (RunPowerCfg(new[] { "/setactive", guid }) == 0);

            if (activated)
            {
                string nowActive = GetActiveSchemeGuid();
                if (!string.Equals(nowActive, guid, StringComparison.OrdinalIgnoreCase))
                    activated = false;
            }
        }

        RefreshPlansAndIcon();

        if (activated)
        {
            if (_temporaryAlwaysOnActive && !keepTemporaryAlwaysOn)
                ClearTemporaryAlwaysOnState();
            // Handle Night Light immediately so it cannot be held up by an
            // Energy Saver policy transition from the previous mode.
            HandleTvTransition(guid);
            ApplyScreenSaverForPlan(guid);
            HandleNightLightForPlan(guid);

            // Energy Saver / Power Mode changes remain asynchronous.
            QueueSpecialModeReconcile();

            if (keepTemporaryAlwaysOn && _temporaryAlwaysOnActive)
                UpdateTrayIcon();
        }

        return activated;
    }

    private void PreselectIconForGuid(string guid)
    {
        Icon icon = IconForGuid(guid);
        if (icon != null) { tray.Icon = icon; lastIcon = icon; }
    }

    private void RefreshPlansAndIcon() { EnsurePlanList(); string current = GetActiveSchemeGuid(); if (!string.IsNullOrEmpty(current)) activeGuid = current; UpdateTrayIcon(); }

    private void EnsurePlanList() { plans = ListPlans(); }

    private void UpdateTrayIcon()
    {
        Icon icon = exeIcon;

        if (_temporaryAlwaysOnActive)
        {
            string variant = iconSetPref == IconSet.Auto ? (SystemIsLight() ? "Dark" : "Light") : (iconSetPref == IconSet.Light ? "Light" : "Dark");
            Icon activeIcon;
            if (icons.TryGetValue("BoltActive." + variant, out activeIcon) && activeIcon != null)
                icon = activeIcon;
            else
            {
                Icon fallback;
                if (icons.TryGetValue("Bolt." + variant, out fallback) && fallback != null) icon = fallback;
            }

            UpdateTemporaryTrayTooltip();
        }
        else
        {
            if (!string.IsNullOrEmpty(activeGuid)) { Icon chosen = IconForGuid(activeGuid); if (chosen != null) icon = chosen; }
            string activeName = FindPlanName(activeGuid != null ? activeGuid : "");
            tray.Text = string.IsNullOrEmpty(activeName) ? L("Switch Power Plan", "Cambiar plan de energía") : TrimForTray(activeName);
        }

        if (icon == null) icon = exeIcon != null ? exeIcon : SystemIcons.Application;
        tray.Icon = icon; lastIcon = icon;
    }

    private string TemporaryTrayText(TimeSpan elapsed)
    {
        string text;
        if (_temporaryEndAction == TemporaryEndAction.ReturnToSlot)
            text = string.IsNullOrEmpty(FindPlanName(_temporaryReturnGuid))
                ? L("Always On (temporary)", "Siempre encendido (temporal)")
                : L("Always On (temporary) → return " + _temporaryReturnSlot, "Siempre encendido (temporal) → volver a " + _temporaryReturnSlot);
        else text = L("Always On (temporary) → ", "Siempre encendido (temporal) → ") + TemporaryEndActionName(_temporaryEndAction);
        if (_temporaryTrigger == TemporaryAlwaysOnTrigger.DataActivity)
            return TrimForTray(TransferPhaseText() + " | " + L("Keep awake", "Sesi\u00f3n temporal"));
        if (_temporaryTrigger != TemporaryAlwaysOnTrigger.Duration) return TrimForTray(text);
        long seconds = (long)Math.Max(0, Math.Ceiling((_temporaryDurationLimit - elapsed).TotalSeconds));
        string left = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", seconds / 3600, seconds / 60 % 60, seconds % 60);
        string suffix = L(" · Left ", " · Queda ") + left;
        // NotifyIcon allows 63 characters; reserve the countdown before trimming.
        text = TrimForTray(text);
        if (text.Length > 63 - suffix.Length) text = text.Substring(0, 63 - suffix.Length);
        return text + suffix;
    }

    private void UpdateTemporaryTrayTooltip()
    {
        if (!_temporaryAlwaysOnActive || tray == null) return;
        string text = TemporaryTrayText(_temporaryDuration.Elapsed);
        if (tray.Text != text) tray.Text = text;
    }

    private string TemporaryEndActionName(TemporaryEndAction action)
    {
        switch (action)
        {
            case TemporaryEndAction.ReturnToSlot: return L("Return to slot", "Volver a la ranura");
            case TemporaryEndAction.Lock: return L("Lock", "Bloquear");
            case TemporaryEndAction.Sleep: return L("Sleep", "Suspender");
            case TemporaryEndAction.Hibernate: return L("Hibernate", "Hibernar");
            case TemporaryEndAction.ShutDown: return L("Shut down", "Apagar");
            case TemporaryEndAction.Restart: return L("Restart", "Reiniciar");
            case TemporaryEndAction.Nothing: return L("Nothing", "Nada");
            default: return "";
        }
    }

    private Icon IconForGuid(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return null;
        EnsureDefaultSlots();
        char? slotKey = null;
        foreach (var kv in slots) if (string.Equals(kv.Value.Guid, guid, StringComparison.OrdinalIgnoreCase)) { slotKey = kv.Key; break; }
        if (slotKey == null) return null;

        string variant = iconSetPref == IconSet.Auto ? (SystemIsLight() ? "Dark" : "Light") : (iconSetPref == IconSet.Light ? "Light" : "Dark");
        if (IsStandardSlot(slotKey.Value))
        {
            string slotName = slotKey.Value == _tvSlot ? "TV" : slotKey.Value == 'A' ? "Desktop" :
                (slotKey.Value == 'B' ? "Laptop" :
                (slotKey.Value == 'C' ? "Bolt" :
                (slotKey.Value == 'D' ? "Moon" :
                (slotKey.Value == 'E' ? "Balanced" : "EnergySave"))));
            Icon embedded; return icons.TryGetValue(slotName + "." + variant, out embedded) ? embedded : null;
        }

        SlotConfig sc = slots[slotKey.Value];
        string desiredPath = variant == "Light" ? sc.LightIconPath : sc.DarkIconPath;
        // Deliberately do not generate an automatic counterpart. If the user
        // configured only one variant, the other variant remains empty and the
        // tray uses a stable neutral Windows icon when this variant is missing.
        return GetCustomTrayIcon(desiredPath, 16);
    }

    private Icon LoadIconFromFileCached(string path, int size = 16)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > IconArtworkMaxBytes) return null;
            string ext = info.Extension.ToLowerInvariant();
            if (ext != ".png" && ext != ".ico") return null;
            string key = info.FullName + "|" + size + "|" + info.LastWriteTimeUtc.Ticks + "|" + info.Length;
            Icon cached;
            if (fileIcons.TryGetValue(key,out cached)) return cached;
            using (var input = new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete))
            using (var bitmap = ReadScaledIconArtwork(input,size,ext == ".png" ? 1 : 0))
            {
                if (bitmap == null) return null;
                Icon icon = MakeOwnedTrayIcon(bitmap);
                fileIcons[key] = icon;
                return icon;
            }
        }
        catch { return null; }
    }
    private static string TrimForTray(string s) { s = (s != null) ? s.Replace("\r", "").Replace("\n", " · ") : ""; return s.Length > 63 ? s.Substring(0, 63) : s; }

    private string FindPlanName(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return "";
        foreach (Plan p in plans) if (string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase)) return p.Name;
        return guid;
    }

    private static List<Plan> ListPlans()
    {
        var list = new List<Plan>();
        if (_blockLaunch || Environment.HasShutdownStarted) return list;
        string active = GetActiveSchemeGuid();
        uint index = 0, size = (uint)Marshal.SizeOf(typeof(Guid));
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            while (index < 4096)
            {
                size = (uint)Marshal.SizeOf(typeof(Guid));
                uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, index, buf, ref size);
                if (rc == ERROR_NO_MORE_ITEMS) break;
                if (rc != 0 || size != Marshal.SizeOf(typeof(Guid)))
                {
                    LogSpecialIntegration("ListPlans", "PowerEnumerate stopped: " + rc + " at " + index);
                    break;
                }
                Guid g = (Guid)Marshal.PtrToStructure(buf, typeof(Guid));
                string name = ReadFriendlyName(g);
                list.Add(new Plan { Guid = g.ToString(), Name = !string.IsNullOrEmpty(name) ? name : g.ToString(), IsActive = string.Equals(active, g.ToString(), StringComparison.OrdinalIgnoreCase) });
                index++; size = (uint)Marshal.SizeOf(typeof(Guid));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    private static string ReadFriendlyName(Guid scheme)
    {
        uint needed = 0;
        uint probe = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref needed);
        if ((probe != 0 && probe != 234) || needed < 2 || needed > 65536) return null;
        IntPtr mem = Marshal.AllocHGlobal((int)needed);
        try { return PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, mem, ref needed) == 0 ? Marshal.PtrToStringUni(mem) : null; }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static string GetActiveSchemeGuid()
    {
        try { IntPtr ptr; if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero) { Guid g = (Guid)Marshal.PtrToStructure(ptr, typeof(Guid)); LocalFree(ptr); return g.ToString(); } } catch { }
        return "";
    }

    internal static void LogAndShow(string where, Exception ex)
    {
        try { File.AppendAllText(LogPath, string.Format("==== {0} {1} ====\r\n{2}: {3}\r\n{4}\r\n\r\n", DateTime.Now.ToShortDateString(), DateTime.Now.ToLongTimeString(), where, ex != null ? ex.Message : "(null)", ex != null ? ex.ToString() : "(no stack)")); MessageBox.Show((ex != null ? ex.Message : "(no exception)") + "\r\n\r\nLog: " + LogPath, "SwitchPowerTray error", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
    }

    protected override void ExitThreadCore()
    {
        if (_temporaryAlwaysOnActive && !Environment.HasShutdownStarted)
        {
            string returnGuid = _temporaryReturnGuid;
            ClearTemporaryAlwaysOnState();
            if (!string.IsNullOrEmpty(returnGuid))
            {
                try { TrySetActive(returnGuid); } catch { }
            }
        }

        try { if (_temporaryAlwaysOnTimer != null) { _temporaryAlwaysOnTimer.Stop(); _temporaryAlwaysOnTimer.Dispose(); } } catch { }
        DisposeFeatureResources();
        BeginShutdown("Context.ExitThreadCore");
        if (powerNotifyHandle != IntPtr.Zero) PowerUnregisterFromEffectivePowerModeNotifications(powerNotifyHandle);
        try { if (endWatcher != null) endWatcher.Dispose(); if (themeWatcher != null) themeWatcher.Dispose(); if (tray != null) { tray.Visible = false; tray.Dispose(); } if (exeIcon != null) exeIcon.Dispose(); } catch { }
        foreach (var kv in icons) if (kv.Value != null) kv.Value.Dispose(); 
        foreach (var kv in fileIcons) if (kv.Value != null) kv.Value.Dispose(); 
        icons.Clear(); fileIcons.Clear();
        base.ExitThreadCore();
    }

    private void LoadAllIcons()
    {
        AddIcon("Desktop.Dark", RES_DESKTOP_DARK);
        AddIcon("Desktop.Light", RES_DESKTOP_LIGHT);
        AddIcon("Laptop.Dark", RES_LAPTOP_DARK);
        AddIcon("Laptop.Light", RES_LAPTOP_LIGHT);
        AddIcon("Bolt.Dark", RES_BOLT_DARK);
        AddIcon("Bolt.Light", RES_BOLT_LIGHT);
        AddIcon("BoltActive.Dark", RES_BOLT_ACTIVE_DARK);
        AddIcon("BoltActive.Light", RES_BOLT_ACTIVE_LIGHT);
        AddIcon("Moon.Dark", RES_MOON_DARK);
        AddIcon("Moon.Light", RES_MOON_LIGHT);
        AddIcon("Balanced.Dark", RES_BALANCED_DARK);
        AddIcon("Balanced.Light", RES_BALANCED_LIGHT);
        AddIcon("EnergySave.Dark", RES_ENERGYSAVE_DARK);
        AddIcon("EnergySave.Light", RES_ENERGYSAVE_LIGHT);
        AddIcon("TV.Dark", "Icon.TV.Dark.ico");
        AddIcon("TV.Light", "Icon.TV.Light.ico");
    }

    private void AddIcon(string key, string resName) { Icon ic = LoadEmbeddedIcon(resName); if (ic != null) icons[key] = ic; }

    private static Icon LoadEmbeddedIcon(string logicalName) { try { using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)) { if (s != null) return new Icon(s); } } catch { } return null; }

    private bool SystemIsLight() { try { using (RegistryKey p = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) { if (p != null) { object v = p.GetValue("AppsUseLightTheme"); if (v is int) return ((int)v) != 0; } } } catch { } return true; }

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            string oldA = null, oldB = null, oldC = null, oldD = null;
            string cycleSelection = null;
            bool cycleConfigLoaded = false;
            foreach (string line in File.ReadAllLines(ConfigPath))
            {
                string[] kv = line.Split(new[] { '=' }, 2); if (kv.Length != 2) continue;
                string k = kv[0].Trim().ToUpperInvariant(), v = kv[1].Trim();
                if (k == "SLOT")
                {
                    string[] parts = v.Split('|');
                    if (parts.Length >= 1 && parts[0].Length == 1)
                    {
                        char c = char.ToUpperInvariant(parts[0][0]);
                        if (c >= 'A' && c <= 'Z')
                        {
                            SlotConfig sc; if (!slots.TryGetValue(c, out sc)) sc = new SlotConfig { Key = c };
                            if (parts.Length >= 2) sc.Guid = parts[1] ?? ""; if (parts.Length >= 3) sc.LightIconPath = parts[2] ?? ""; if (parts.Length >= 4) sc.DarkIconPath = parts[3] ?? "";
                            if (IsStandardSlot(c)) { sc.LightIconPath = ""; sc.DarkIconPath = ""; }
                            slots[c] = sc;
                        }
                    }
                }
                else if (k == "EXPLICITPLANS")
                {
                    foreach (char c in v) if (c >= 'A' && c <= 'Z') explicitPlanSlots.Add(c);
                }
                else if (LoadFeatureConfig(k, v)) { }
                else if (k == "GUIDA") oldA = v; else if (k == "GUIDB") oldB = v; else if (k == "GUIDC") oldC = v; else if (k == "GUIDD") oldD = v;
                else if (k == "ICONSET") { try { iconSetPref = (IconSet)Enum.Parse(typeof(IconSet), v, true); } catch { } }
                else if (k == "LANG") { languageLoadedFromConfig = true; uiLanguage = (string.Equals(v, "Spanish", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "Español", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "Es", StringComparison.OrdinalIgnoreCase)) ? UiLanguage.Spanish : UiLanguage.English; }
                else if (k == "NIGHTAUTO") { _nightLightEnabledByApp = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)); }
                else if (k == "CYCLE") { cycleSelection = v ?? ""; cycleConfigLoaded = true; }
                else if (k == "CYCLEORDER")
                {
                    cycleOrder.Clear();
                    foreach (char c in (v ?? "")) if (c >= 'A' && c <= 'Z' && !cycleOrder.Contains(c)) cycleOrder.Add(c);
                }
            }
            if (slots.Count == 0 && (oldA != null || oldB != null || oldC != null || oldD != null))
            {
                if (oldA != null) slots['A'] = new SlotConfig { Key = 'A', Guid = oldA }; if (oldB != null) slots['B'] = new SlotConfig { Key = 'B', Guid = oldB }; if (oldC != null) slots['C'] = new SlotConfig { Key = 'C', Guid = oldC }; if (oldD != null) slots['D'] = new SlotConfig { Key = 'D', Guid = oldD };
            }

            if (cycleConfigLoaded)
            {
                foreach (KeyValuePair<char, SlotConfig> kv in slots)
                    kv.Value.CycleEnabled = cycleSelection.IndexOf(kv.Key) >= 0;
            }

            if (cycleOrder.Count == 0)
            {
                if (cycleConfigLoaded)
                {
                    foreach (char c in cycleSelection)
                        if (c >= 'A' && c <= 'Z' && !cycleOrder.Contains(c)) cycleOrder.Add(c);
                }
                else
                {
                    foreach (KeyValuePair<char, SlotConfig> kv in slots)
                        if (!cycleOrder.Contains(kv.Key)) cycleOrder.Add(kv.Key);
                }
            }

            foreach (char c in new[] { 'A', 'B', 'C', 'D', 'E', 'F' }) { SlotConfig sc; if (slots.TryGetValue(c, out sc)) { sc.LightIconPath = ""; sc.DarkIconPath = ""; slots[c] = sc; } }
        }
        catch { }
    }

    private bool SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir); EnsureDefaultSlots(); var lines = new List<string>();
            foreach (var kv in slots) { SlotConfig s = kv.Value; lines.Add("SLOT=" + s.Key + "|" + (s.Guid ?? "") + "|" + (IsStandardSlot(s.Key) ? "" : (s.LightIconPath ?? "")) + "|" + (IsStandardSlot(s.Key) ? "" : (s.DarkIconPath ?? ""))); }
            List<char> normalizedOrder = GetNormalizedCycleOrder();
            cycleOrder.Clear();
            cycleOrder.AddRange(normalizedOrder);

            StringBuilder cycle = new StringBuilder();
            foreach (char key in cycleOrder)
            {
                SlotConfig sc;
                if (slots.TryGetValue(key, out sc) && sc.CycleEnabled) cycle.Append(key);
            }
            lines.Add("CYCLE=" + cycle.ToString());
            lines.Add("CYCLEORDER=" + new string(cycleOrder.ToArray()));
            lines.Add("ICONSET=" + iconSetPref.ToString()); lines.Add("LANG=" + uiLanguage.ToString()); lines.Add("NIGHTAUTO=" + (_nightLightEnabledByApp ? "1" : "0"));
            var explicitKeys = new List<char>(explicitPlanSlots);
            explicitKeys.Sort(); lines.Add("EXPLICITPLANS=" + new string(explicitKeys.ToArray()));
            SaveFeatureConfig(lines);
            WriteAllLinesAtomic(ConfigPath, lines.ToArray());
            return true;
        }
        catch (Exception ex) { LogSpecialIntegration("SaveConfig", ex.Message); return false; }
    }
}

// Additional settings are kept separate from the existing trigger/snapshot UI.
public sealed partial class TrayContext
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint flags);
    private readonly Func<uint, uint> _temporaryAwakeRequestWriter = SetThreadExecutionState;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, IntPtr value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool GetSystemParameter(uint action, uint parameter, ref int value, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 1, ES_DISPLAY_REQUIRED = 2;
    private uint _temporaryAwakeFlags;
    private const uint SPI_GETSCREENSAVEACTIVE = 0x10, SPI_SETSCREENSAVEACTIVE = 0x11;
    private const uint SPI_GETSCREENSAVETIMEOUT = 0x0E, SPI_SETSCREENSAVETIMEOUT = 0x0F;
    private ContextMenuStrip _trayMenu;
    private NativeWindow _trayMenuHost;
    private bool _temporaryAwakeRequest;
    private readonly Stopwatch _temporaryDuration = new Stopwatch();
    private TimeSpan _temporaryDurationLimit;
    private System.Windows.Forms.Timer _featureTimer;
    private System.Windows.Forms.Timer _holdTimer;

    private uint TemporaryAwakeFlags()
    {
        bool keepDisplay = !_temporaryDisplayOffTriggered && !_screenSaverDisplayOffGuard &&
            (!_temporaryDisplayOffEnabled || _temporaryDisplayOffDelayMinutes > 0);
        return ES_CONTINUOUS | ES_SYSTEM_REQUIRED | (keepDisplay ? ES_DISPLAY_REQUIRED : 0U);
    }

    private bool ApplyTemporaryAwakeRequest(bool force, Func<uint, uint> request)
    {
        uint flags = TemporaryAwakeFlags();
        lock (_specialModeLock)
        {
            if (!force && _temporaryAwakeRequest && _temporaryAwakeFlags == flags) return true;
            if (request(flags) == 0) return false;
            _temporaryAwakeRequest = true; _temporaryAwakeFlags = flags;
        }
        return true;
    }

    // Override idle sleep and display-off while TAO runs. Drop only the display
    // requirement before explicit display-off. Never change saved power settings.
    private bool AcquireTemporaryAwakeRequest()
    {
        return ApplyTemporaryAwakeRequest(true, _temporaryAwakeRequestWriter);
    }

    private void ReleaseTemporaryAwakeRequest()
    {
        if (!_temporaryAwakeRequest) return;
        _temporaryAwakeRequestWriter(ES_CONTINUOUS);
        _temporaryAwakeRequest = false;
        _temporaryAwakeFlags = 0;
        // Deliberately no monitor-on command here or in the end-action code.
    }

    // Screen saver enablement is a session override, never a saved profile override.
    private bool _temporaryScreenSaverSessionActive, _temporaryScreenSaverRestorePending;
    private string _temporaryScreenSaverBaseGuid = "";
    private ScreenSaverConfig _temporaryScreenSaverRestore, _temporaryScreenSaverApplied;

    // This guard can outlive Temporary Always On: expiry must not re-enable a
    // screen saver while the display is still off. Saved profiles stay intact.
    private bool _screenSaverDisplayOffGuard, _screenSaverDisplayOffSawOff, _screenSaverDisplayOffWakeSeen;
    private bool _screenSaverDisplayOffCommandInProgress, _screenSaverDisplayOffRestoring;
    private bool _screenSaverDisplayOffInputKnown;
    private bool _screenSaverDisplayOffRestoreFailureLogged;
    private DateTime _screenSaverDisplayOffRetryUtc;
    private uint _screenSaverDisplayOffInputTick;
    private int _screenSaverDisplayState = -1;
    private string _screenSaverDisplayOffGuid = "";
    private ScreenSaverConfig _screenSaverDisplayOffResume, _screenSaverDisplayOffDeferredProfile;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size, Tick; }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static bool TryReadLastInput(out uint tick)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
        bool ok = GetLastInputInfo(ref info); tick = info.Tick; return ok;
    }

    private bool ConfigureScreenSaverDisplayOffGuard(string guid, ScreenSaverConfig current, Func<bool, bool> applyEnabled)
    {
        if (string.IsNullOrEmpty(guid) || current == null || !applyEnabled(false)) return false;
        if (_screenSaverDisplayOffGuard) return true;
        _screenSaverDisplayOffGuid = guid;
        _screenSaverDisplayOffResume = current.Copy();
        _screenSaverDisplayOffDeferredProfile = null;
        _screenSaverDisplayOffGuard = true;
        _screenSaverDisplayOffSawOff = _screenSaverDisplayOffWakeSeen = _screenSaverDisplayOffInputKnown = false;
        _screenSaverDisplayOffRestoreFailureLogged = false;
        _screenSaverDisplayOffRetryUtc = DateTime.MinValue;
        return true;
    }

    private bool DeferScreenSaverProfileWhileDisplayOff(string guid, ScreenSaverConfig config)
    {
        if (!_screenSaverDisplayOffGuard) return false;
        _screenSaverDisplayOffGuid = guid;
        _screenSaverDisplayOffDeferredProfile = config == null ? null : config.Copy();
        if (config != null) _screenSaverDisplayOffResume = config.Copy();
        return true;
    }

    private void HandleScreenSaverDisplayState(int state)
    {
        if (state < 0 || state > 2) return;
        _screenSaverDisplayState = state;
        if (!_screenSaverDisplayOffGuard) return;
        if (state == 0)
        { _screenSaverDisplayOffSawOff = true; _screenSaverDisplayOffWakeSeen = false; }
        else if (_screenSaverDisplayOffSawOff && !_screenSaverDisplayOffCommandInProgress)
            _screenSaverDisplayOffWakeSeen = true;
        // Restore from the timer, outside Windows' power-notification callback.
    }

    private bool CompleteScreenSaverDisplayOffGuard(Func<bool, bool> applyEnabled)
    {
        if (!_screenSaverDisplayOffGuard) return true;
        if (!_screenSaverDisplayOffWakeSeen || _screenSaverDisplayOffCommandInProgress || _screenSaverDisplayOffResume == null) return false;
        if (!applyEnabled(_screenSaverDisplayOffResume.Enabled)) return false;
        _screenSaverDisplayOffGuard = _screenSaverDisplayOffSawOff = _screenSaverDisplayOffWakeSeen = false;
        _screenSaverDisplayOffInputKnown = false;
        _screenSaverDisplayOffRestoreFailureLogged = false;
        _screenSaverDisplayOffRetryUtc = DateTime.MinValue;
        _screenSaverDisplayOffGuid = "";
        _screenSaverDisplayOffResume = _screenSaverDisplayOffDeferredProfile = null;
        return true;
    }

    private void CheckScreenSaverDisplayOffWake()
    {
        if (!_screenSaverDisplayOffGuard || _screenSaverDisplayOffCommandInProgress) return;
        if (_screenSaverDisplayOffSawOff && _screenSaverDisplayState > 0) _screenSaverDisplayOffWakeSeen = true;
        uint input;
        if (!_screenSaverDisplayOffWakeSeen && TryReadLastInput(out input))
        {
            // Only use input as a fallback when no notification reports the display
            // still off. This does not inject input, reset idle timers or wake it.
            if (_screenSaverDisplayOffInputKnown && input != _screenSaverDisplayOffInputTick &&
                (_screenSaverDisplayState != 0 || themeWatcher == null || !themeWatcher.HasDisplayNotifications))
                _screenSaverDisplayOffWakeSeen = true;
            else if (!_screenSaverDisplayOffInputKnown)
            { _screenSaverDisplayOffInputTick = input; _screenSaverDisplayOffInputKnown = true; }
        }
        if (!_screenSaverDisplayOffWakeSeen || DateTime.UtcNow < _screenSaverDisplayOffRetryUtc) return;
        string guid = GetActiveSchemeGuid();
        if (!string.Equals(guid, _screenSaverDisplayOffGuid, StringComparison.OrdinalIgnoreCase))
            DeferScreenSaverProfileWhileDisplayOff(guid, ScreenSaverForPlan(guid));
        _screenSaverDisplayOffRestoring = true;
        try
        {
            if (!CompleteScreenSaverDisplayOffGuard(delegate(bool enabled)
            {
                if (_screenSaverDisplayOffDeferredProfile == null) return SetWindowsScreenSaverRuntimeEnabled(enabled);
                if (!WriteWindowsScreenSaver(_screenSaverDisplayOffDeferredProfile)) return false;
                QueueNativeScreenSaverRefresh(_screenSaverDisplayOffDeferredProfile);
                return true;
            }))
            {
                _screenSaverDisplayOffRetryUtc = DateTime.UtcNow.AddSeconds(5);
                if (!_screenSaverDisplayOffRestoreFailureLogged)
                {
                    _screenSaverDisplayOffRestoreFailureLogged = true;
                    LogSpecialIntegration("ScreenSaver", "Could not restore the screen saver after display wake; will retry.");
                }
            }
        }
        finally { _screenSaverDisplayOffRestoring = false; }
    }

    private bool ApplyTemporaryScreenSaverChoice(bool enabled, Func<bool, bool> applyEnabled)
    {
        if (!_screenSaverDisplayOffGuard) return applyEnabled(enabled);
        if (!applyEnabled(false)) return false;
        _screenSaverDisplayOffResume.Enabled = enabled;
        return true;
    }

    private bool ValidateTemporaryScreenSaverStart(IWin32Window owner, string baseGuid, bool? enabled)
    {
        if (string.IsNullOrEmpty(baseGuid) || !string.Equals(baseGuid, GetActiveSchemeGuid(), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(owner, L("The active power plan changed. Reopen the setup to use the current profile.", "El plan activo cambió. Abre de nuevo la configuración para usar el perfil actual."));
            return false;
        }
        if (enabled != true) return true;
        try
        {
            ScreenSaverConfig config = ReadWindowsScreenSaver();
            if (!File.Exists(config.Path) || !string.Equals(Path.GetExtension(config.Path), ".scr", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(owner, L("Choose a screen saver first under Settings > Screen saver and projection > Screen saver.",
                    "Primero elige un protector en Configuraci\u00f3n > Protector de pantalla y proyecci\u00f3n > Protector de pantalla."));
                return false;
            }
            return true;
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message); return false; }
    }

    private bool SetTemporaryScreenSaverEnabled(bool enabled)
    {
        return ApplyTemporaryScreenSaverChoice(enabled, SetWindowsScreenSaverRuntimeEnabled);
    }

    private bool SetWindowsScreenSaverRuntimeEnabled(bool enabled)
    {
        ScreenSaverConfig previous;
        try { previous = ReadWindowsScreenSaver(); }
        catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); return false; }
        if (previous.Enabled == enabled) { _observedScreenSaverSignature = ScreenSaverSignature(previous); return true; }
        _writingScreenSaver = true;
        try
        {
            // SENDCHANGE only: preserve the registry's saved enablement, file and timeout.
            if (SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, enabled ? 1U : 0U, IntPtr.Zero, 2) && ReadWindowsScreenSaver().Enabled == enabled) return true;
            SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, previous.Enabled ? 1U : 0U, IntPtr.Zero, 2);
            return false;
        }
        catch (Exception ex)
        {
            try { SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, previous.Enabled ? 1U : 0U, IntPtr.Zero, 2); } catch { }
            LogSpecialIntegration("ScreenSaver", ex.Message); return false;
        }
        finally
        {
            try { _observedScreenSaverSignature = ScreenSaverSignature(ReadWindowsScreenSaver()); } catch { }
            _writingScreenSaver = false;
        }
    }

    private bool ConfigureTemporaryScreenSaverSession(string baseGuid, ScreenSaverConfig baseline, bool enabled, Func<bool, bool> applyEnabled)
    {
        if (_temporaryScreenSaverSessionActive || _temporaryScreenSaverRestorePending || string.IsNullOrEmpty(baseGuid) || baseline == null) return false;
        if (!applyEnabled(enabled)) return false;
        _temporaryScreenSaverBaseGuid = baseGuid;
        _temporaryScreenSaverRestore = baseline.Copy();
        _temporaryScreenSaverApplied = baseline.Copy(); _temporaryScreenSaverApplied.Enabled = enabled;
        _temporaryScreenSaverSessionActive = true;
        return true;
    }

    private bool StartTemporaryScreenSaverSession(string baseGuid, bool? enabled)
    {
        try
        {
            if (!string.Equals(baseGuid, GetActiveSchemeGuid(), StringComparison.OrdinalIgnoreCase)) return false;
            if (_temporaryScreenSaverRestorePending)
            {
                if (string.Equals(baseGuid, _temporaryScreenSaverBaseGuid, StringComparison.OrdinalIgnoreCase)) EndTemporaryScreenSaverSession();
                else DiscardTemporaryScreenSaverSession();
            }
            if (!enabled.HasValue) return !_temporaryScreenSaverRestorePending;
            return ConfigureTemporaryScreenSaverSession(baseGuid, ReadWindowsScreenSaver(), enabled.Value, SetTemporaryScreenSaverEnabled);
        }
        catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); return false; }
    }

    private void DiscardTemporaryScreenSaverSession()
    {
        _temporaryScreenSaverSessionActive = _temporaryScreenSaverRestorePending = false;
        _temporaryScreenSaverBaseGuid = ""; _temporaryScreenSaverRestore = _temporaryScreenSaverApplied = null;
    }

    private bool RestoreTemporaryScreenSaverSession(Func<bool, bool> applyEnabled)
    {
        if (!_temporaryScreenSaverSessionActive && !_temporaryScreenSaverRestorePending) return true;
        _temporaryScreenSaverSessionActive = false;
        if (_temporaryScreenSaverRestore != null && applyEnabled(_temporaryScreenSaverRestore.Enabled))
        { DiscardTemporaryScreenSaverSession(); return true; }
        _temporaryScreenSaverRestorePending = true;
        return false;
    }

    private void EndTemporaryScreenSaverSession()
    {
        if (Environment.HasShutdownStarted || _blockLaunch) { DiscardTemporaryScreenSaverSession(); return; }
        if (!RestoreTemporaryScreenSaverSession(SetTemporaryScreenSaverEnabled))
            LogSpecialIntegration("ScreenSaver", "Could not restore screen saver enablement; will retry while the starting profile remains active.");
    }

    private ScreenSaverConfig ScreenSaverChoiceForPersistence(ScreenSaverConfig current, string guid)
    {
        if (_screenSaverDisplayOffGuard && _screenSaverDisplayOffDeferredProfile == null &&
            string.Equals(guid, _screenSaverDisplayOffGuid, StringComparison.OrdinalIgnoreCase))
        {
            current = current.Copy();
            if (!current.Enabled && !string.IsNullOrEmpty(current.Path)) current.Enabled = _screenSaverDisplayOffResume.Enabled;
            _screenSaverDisplayOffResume = current.Copy();
        }
        if ((!_temporaryScreenSaverSessionActive && !_temporaryScreenSaverRestorePending) ||
            !string.Equals(guid, _temporaryScreenSaverBaseGuid, StringComparison.OrdinalIgnoreCase)) return current;
        var stored = current.Copy();
        // A timeout/file edit must not save the temporary checkbox's enablement to the base plan.
        // A real enabled-state change or selecting None explicitly remains a user setting.
        if (current.Enabled == _temporaryScreenSaverApplied.Enabled && !string.IsNullOrEmpty(current.Path))
            stored.Enabled = _temporaryScreenSaverRestore.Enabled;
        _temporaryScreenSaverRestore = stored.Copy(); _temporaryScreenSaverApplied = current.Copy();
        return stored;
    }

    private void EnsureTemporaryTimer()
    {
        if (_temporaryAlwaysOnTimer == null)
        {
            _temporaryAlwaysOnTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _temporaryAlwaysOnTimer.Tick += delegate
            {
                CheckTemporaryAlwaysOnDisplayOff();
                CheckTemporaryAlwaysOnTrigger();
                CheckTemporaryImmediateScreenSaver();
                UpdateTemporaryTrayTooltip();
            };
        }
        _temporaryAlwaysOnTimer.Stop();
    }

    private void ShowQuickTemporaryDialog()
    {
        if (_temporaryAlwaysOnActive) return;
        CheckScreenSaverDisplayOffWake();
        string screenSaverBaseGuid = GetActiveSchemeGuid();
        using (Form f = CreateSettingsForm(L("Quick Temporary Always On", "Siempre encendido temporal rápido"), 510, 425))
        {
            f.Controls.Add(new Label { Left = 16, Top = 16, Width = 478, Height = 60,
                Text = L("Keep the device awake for the entered time without changing your power plan, brightness, Night light or Energy Saver. You can optionally turn the display off during the session.",
                         "Mantén el equipo despierto sin cambiar el plan, brillo, Luz nocturna ni Ahorro de energía. Puedes apagar la pantalla durante la sesión.") });
            f.Controls.Add(new Label { Left = 16, Top = 88, Width = 170, Text = L("Duration (minutes)", "Duración (minutos)") });
            var minutes = new NumericUpDown { Left = 210, Top = 84, Width = 120, Minimum = 1, Maximum = 10080, Value = 30 };
            f.Controls.Add(minutes);
            var displayOff = new CheckBox { Name = "QuickDisplayOff", Left = 16, Top = 130, Width = 476, Height = 30,
                Text = L("Turn display off during Temporary Always On session", "Apagar la pantalla durante Siempre encendido temporal") };
            var displayTiming = new Panel { Left = 16, Top = 166, Width = 476, Height = 40 };
            var immediately = new RadioButton { Name = "QuickDisplayImmediately", Left = 0, Top = 4, Width = 222, Height = 28,
                Text = L("Immediately after Start", "Inmediatamente al iniciar"), Checked = true };
            var after = new RadioButton { Name = "QuickDisplayAfter", Left = 228, Top = 4, Width = 68, Height = 28,
                Text = L("After", "Después") };
            var displayMinutes = new NumericUpDown { Name = "QuickDisplayMinutes", Left = 304, Top = 5, Width = 74,
                Minimum = 1, Maximum = 10080, Value = 5 };
            var minutesUnit = new Label { Left = 386, Top = 9, Width = 62, Text = "min" };
            displayTiming.Controls.AddRange(new Control[] { immediately, after, displayMinutes, minutesUnit });
            Action syncDisplayTiming = delegate
            {
                displayTiming.Enabled = displayOff.Checked;
                displayMinutes.Enabled = displayOff.Checked && after.Checked;
            };
            displayOff.CheckedChanged += delegate { syncDisplayTiming(); };
            after.CheckedChanged += delegate { syncDisplayTiming(); };
            syncDisplayTiming();
            f.Controls.Add(displayOff); f.Controls.Add(displayTiming);
            var screenSaverCheck = CreateTemporarySaverChoice("QuickScreenSaverEnabled");
            screenSaverCheck.SetBounds(16, 216, 478, 26);
            var screenSaverImmediately = new CheckBox { Name = "QuickScreenSaverImmediately", Left = 34, Top = 246, Width = 458, Height = 26,
                Text = L("Start screen saver immediately", "Iniciar el protector de pantalla inmediatamente") };
            f.Controls.Add(screenSaverCheck);
            f.Controls.Add(screenSaverImmediately);
            WireTemporaryStartOptions(screenSaverCheck, screenSaverImmediately, displayOff, immediately);
            f.Controls.Add(new Label { Left = 16, Top = 280, Width = 478, Height = 60,
                Text = L("Uses the profile's saver. Immediate saver and immediate display-off exclude each other. Saver first, then delayed display-off is allowed.",
                         "Usa el protector del perfil. El inicio inmediato excluye el apagado inmediato. Puedes iniciar el protector y apagar la pantalla después.") });
            var start = new Button { Left = 274, Top = 368, Width = 100, Height = 32, Text = L("Start", "Iniciar") };
            var cancel = new Button { Left = 384, Top = 368, Width = 100, Height = 32, Text = L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel };
            f.Controls.Add(start); f.Controls.Add(cancel); f.AcceptButton = start; f.CancelButton = cancel;
            start.Click += delegate
            {
                if (!ValidateTemporaryScreenSaverStart(f, screenSaverBaseGuid, ReadTemporarySaverChoice(screenSaverCheck))) return;
                _temporaryTrigger = TemporaryAlwaysOnTrigger.Duration;
                _temporaryEndAction = TemporaryEndAction.Nothing;
                _temporaryReturnGuid = GetActiveSchemeGuid();
                if (displayOff.Checked && after.Checked && displayMinutes.Value >= minutes.Value)
                {
                    MessageBox.Show(f, L("The display-off delay must be shorter than the session duration.",
                        "El retraso para apagar la pantalla debe ser menor que la duración de la sesión."));
                    return;
                }
                ConfigureTemporaryDisplayOff(displayOff.Checked, displayOff.Checked && after.Checked ? (int)displayMinutes.Value : 0);
                if (!ConfigureTemporaryImmediateScreenSaver(screenSaverImmediately.Checked))
                {
                    MessageBox.Show(f, L("Choose immediate screen saver or immediate display-off. You can combine screen saver with delayed display-off.",
                        "Elige el protector inmediato o el apagado inmediato. Puedes combinar el protector con un apagado posterior."));
                    return;
                }
                _temporaryDurationLimit = TimeSpan.FromMinutes((double)minutes.Value);
                _temporaryTriggerDescription = minutes.Value + L(" minutes", " minutos");
                _temporaryAlwaysOnActive = true;
                EnsureTemporaryTimer();
                if (!AcquireTemporaryAwakeRequest())
                {
                    ClearTemporaryAlwaysOnState();
                    MessageBox.Show(f, L("Windows could not start the keep-awake request.", "Windows no pudo iniciar la solicitud para mantener el equipo despierto."));
                    return;
                }
                if (!StartTemporaryScreenSaverSession(screenSaverBaseGuid, ReadTemporarySaverChoice(screenSaverCheck)))
                {
                    ClearTemporaryAlwaysOnState();
                    MessageBox.Show(f, L("Windows could not apply the screen saver choice.", "Windows no pudo aplicar la opción del protector de pantalla."));
                    return;
                }
                _temporaryDuration.Restart();
                _temporaryAlwaysOnTimer.Start();
                UpdateTrayIcon(); f.DialogResult = DialogResult.OK; f.Close();
                ArmTemporaryImmediateScreenSaver();
                CheckTemporaryAlwaysOnDisplayOff();
            };
            f.ShowDialog();
        }
    }

    private static void WireTemporaryStartOptions(ComboBox saverMode, CheckBox saverImmediately, CheckBox displayOff, RadioButton displayImmediately)
    {
        Action syncSaver = delegate
        {
            bool canStart = ReadTemporarySaverChoice(saverMode) == true;
            if (!canStart) saverImmediately.Checked = false;
            saverImmediately.Enabled = canStart;
        };
        saverMode.SelectedIndexChanged += delegate { syncSaver(); };
        saverImmediately.CheckedChanged += delegate
        {
            if (saverImmediately.Checked && displayOff.Checked && displayImmediately.Checked)
                displayOff.Checked = false;
        };
        Action syncDisplay = delegate
        {
            if (displayOff.Checked && displayImmediately.Checked) saverImmediately.Checked = false;
        };
        displayOff.CheckedChanged += delegate { syncDisplay(); };
        displayImmediately.CheckedChanged += delegate { syncDisplay(); };
        syncSaver(); syncDisplay();
    }

    private bool _temporaryImmediateScreenSaverPending;
    private DateTime _temporaryImmediateScreenSaverDueUtc;
    private static readonly UIntPtr SC_SCREENSAVE = new UIntPtr(0xF140);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr window, uint message, UIntPtr parameter, IntPtr data);

    private bool ConfigureTemporaryImmediateScreenSaver(bool requested)
    {
        _temporaryImmediateScreenSaverPending = false;
        _temporaryImmediateScreenSaverDueUtc = DateTime.MinValue;
        if (requested && _temporaryDisplayOffEnabled && _temporaryDisplayOffDelayMinutes <= 0) return false;
        _temporaryImmediateScreenSaverPending = requested;
        // Arm only after the setup closes; its input must not dismiss the saver.
        if (requested) _temporaryImmediateScreenSaverDueUtc = DateTime.MaxValue;
        return true;
    }

    private void ArmTemporaryImmediateScreenSaver()
    {
        if (_temporaryImmediateScreenSaverPending)
            _temporaryImmediateScreenSaverDueUtc = DateTime.UtcNow.AddMilliseconds(750);
    }

    private bool ProcessTemporaryImmediateScreenSaver(DateTime now, Func<bool> startScreenSaver)
    {
        if (!_temporaryImmediateScreenSaverPending) return false;
        if (!_temporaryAlwaysOnActive || _temporaryDisplayOffTriggered || _screenSaverDisplayOffGuard ||
            !_temporaryScreenSaverSessionActive || _temporaryScreenSaverApplied == null || !_temporaryScreenSaverApplied.Enabled)
        {
            _temporaryImmediateScreenSaverPending = false;
            return false;
        }
        if (now < _temporaryImmediateScreenSaverDueUtc) return false;
        _temporaryImmediateScreenSaverPending = false;
        _temporaryImmediateScreenSaverDueUtc = DateTime.MinValue;
        return startScreenSaver();
    }

    private static bool PostScreenSaverStart(IntPtr window)
    {
        // Ask Windows to start the configured saver, preserving its normal lock
        // behavior. Post to one window, so no other apps or broadcast can launch
        // duplicates, and the tray's keep-awake/display-off timers keep running.
        return window != IntPtr.Zero && PostMessage(window, WM_SYSCOMMAND, SC_SCREENSAVE, IntPtr.Zero);
    }

    private void CheckTemporaryImmediateScreenSaver()
    {
        ProcessTemporaryImmediateScreenSaver(DateTime.UtcNow, delegate
        {
            try
            {
                ScreenSaverConfig current = ReadWindowsScreenSaver();
                if (current.Enabled && File.Exists(current.Path) &&
                    string.Equals(Path.GetExtension(current.Path), ".scr", StringComparison.OrdinalIgnoreCase) &&
                    PostScreenSaverStart(GetDesktopWindow())) return true;
            }
            catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); }
            LogSpecialIntegration("ScreenSaver", "Could not request the immediate screen saver. The request will not be retried after display-off.");
            return false;
        });
    }

    private static Form CreateSettingsForm(string title, int width, int height)
    {
        return new Form { Text = title, ClientSize = new Size(width, height),
            FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            AutoScaleMode = AutoScaleMode.Dpi, MinimizeBox = false, MaximizeBox = false };
    }

    // ---------- Long-click shortcuts ----------
    private char _leftHoldSlot, _rightHoldSlot;
    private int _leftHoldMilliseconds = 2000, _rightHoldMilliseconds = 2000;
    private MouseButtons _heldButton = MouseButtons.None;
    private readonly Stopwatch _holdClock = new Stopwatch();
    private Point _holdPoint;
    private bool _holdFired, _suppressTrayClick;
    private sealed class HoldShortcutReturn
    {
        public string TargetGuid, PreviousGuid;
    }
    private readonly Dictionary<MouseButtons, HoldShortcutReturn> _holdShortcutReturns = new Dictionary<MouseButtons, HoldShortcutReturn>();

    private void OnTrayMouseDown(object sender, MouseEventArgs e)
    {
        // Modern Explorer can deliver the tray's down/up callbacks together at
        // release. The physical-button observer owns timing when enabled.
        if (_holdTimer != null && _holdTimer.Enabled) return;
        _suppressTrayClick = false;
        _heldButton = e.Button; _holdFired = false; _holdPoint = Cursor.Position;
        _holdClock.Restart();
    }

    private void OnTrayMouseUp(object sender, MouseEventArgs e)
    {
        if (_holdTimer != null && _holdTimer.Enabled)
        {
            if (_polledHoldActive && _heldButton == e.Button) FinishPolledHold();
            return; // A deferred callback must not clear an already recognized hold.
        }
        if (_heldButton == e.Button) TryFireHold();
        _suppressTrayClick = _holdFired;
        _heldButton = MouseButtons.None; _holdClock.Reset();
        if (_holdTimer != null) _holdTimer.Stop();
    }

    private void TryFireHold()
    {
        if (_holdFired || _holdCancelled || _heldButton == MouseButtons.None) return;
        char target = _heldButton == MouseButtons.Left ? _leftHoldSlot :
            (_heldButton == MouseButtons.Right ? _rightHoldSlot : '\0');
        int delay = _heldButton == MouseButtons.Left ? _leftHoldMilliseconds : _rightHoldMilliseconds;
        SlotConfig slot;
        if (target == '\0' || _holdClock.ElapsedMilliseconds < delay ||
            !slots.TryGetValue(target, out slot) || string.IsNullOrEmpty(slot.Guid)) return;
        _holdFired = true;
        _suppressTrayClick = true;
        ToggleHoldShortcut(_heldButton, GetActiveSchemeGuid(), TrySetActive);
    }

    private bool ToggleHoldShortcut(MouseButtons button, string currentGuid, Func<string, bool> activate)
    {
        char target = button == MouseButtons.Left ? _leftHoldSlot : (button == MouseButtons.Right ? _rightHoldSlot : '\0');
        SlotConfig slot;
        if (target == '\0' || string.IsNullOrEmpty(currentGuid) || !slots.TryGetValue(target, out slot) || string.IsNullOrEmpty(slot.Guid)) return false;
        string configuredGuid = slot.Guid, destination = configuredGuid;
        bool enteringTarget = !string.Equals(currentGuid, configuredGuid, StringComparison.OrdinalIgnoreCase);
        if (!enteringTarget)
        {
            HoldShortcutReturn previous;
            if (!_holdShortcutReturns.TryGetValue(button, out previous) ||
                !string.Equals(previous.TargetGuid, configuredGuid, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(previous.PreviousGuid) || string.Equals(previous.PreviousGuid, currentGuid, StringComparison.OrdinalIgnoreCase)) return false;
            destination = previous.PreviousGuid;
        }
        if (!activate(destination)) return false;
        if (enteringTarget) _holdShortcutReturns[button] = new HoldShortcutReturn { TargetGuid = configuredGuid, PreviousGuid = currentGuid };
        return true;
    }

    // Only mouse button state is sampled. No global input hook is installed.
    // The exact Shell icon rectangle prevents clicks on other icons/windows
    // from starting a shortcut. Reflection is confined to the .NET NotifyIcon
    // identity because Framework exposes no public handle/ID for GetRect.
    [StructLayout(LayoutKind.Sequential)]
    private struct TrayIconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid GuidItem;
    }
    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref TrayIconIdentifier identifier, out Rect rect);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);

    private static readonly FieldInfo NotifyWindowField = typeof(NotifyIcon).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? typeof(NotifyIcon).GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo NotifyIdField = typeof(NotifyIcon).GetField("id", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? typeof(NotifyIcon).GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic);
    private bool _previousLeftDown, _previousRightDown, _polledHoldActive, _holdCancelled;
    private DateTime _holdSuppressionExpiresUtc;

    private bool TryGetTrayIconBounds(out Rect rect)
    {
        rect = new Rect();
        if (tray == null || !tray.Visible || NotifyWindowField == null || NotifyIdField == null) return false;
        try
        {
            NativeWindow window = NotifyWindowField.GetValue(tray) as NativeWindow;
            if (window == null || window.Handle == IntPtr.Zero) return false;
            var identifier = new TrayIconIdentifier { Size = (uint)Marshal.SizeOf(typeof(TrayIconIdentifier)),
                Window = window.Handle, Id = Convert.ToUInt32(NotifyIdField.GetValue(tray), CultureInfo.InvariantCulture) };
            return Shell_NotifyIconGetRect(ref identifier, out rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top;
        }
        catch { return false; }
    }

    private bool IsPointerOverTrayIcon(Point point)
    {
        Rect rect;
        if (!TryGetTrayIconBounds(out rect) || point.X < rect.Left || point.X >= rect.Right || point.Y < rect.Top || point.Y >= rect.Bottom) return false;
        // A different application might cover a stale overflow rectangle.
        uint hitPid, shellPid;
        IntPtr hitWindow = WindowFromPoint(point), taskbar = FindWindow("Shell_TrayWnd", null);
        if (hitWindow == IntPtr.Zero || taskbar == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hitWindow, out hitPid);
        GetWindowThreadProcessId(taskbar, out shellPid);
        return hitPid != 0 && hitPid == shellPid;
    }

    private static void GetLogicalMouseButtons(out bool left, out bool right)
    {
        bool physicalLeft = (GetAsyncKeyState(1) & 0x8000) != 0;
        bool physicalRight = (GetAsyncKeyState(2) & 0x8000) != 0;
        bool swapped = SystemInformation.MouseButtonsSwapped;
        left = swapped ? physicalRight : physicalLeft;
        right = swapped ? physicalLeft : physicalRight;
    }

    private void RefreshHoldPolling()
    {
        if (_holdTimer == null) return;
        _holdTimer.Stop(); ResetHoldGesture();
        GetLogicalMouseButtons(out _previousLeftDown, out _previousRightDown);
        if (_leftHoldSlot != '\0' || _rightHoldSlot != '\0') _holdTimer.Start();
    }

    private void ResetHoldGesture()
    {
        _heldButton = MouseButtons.None;
        _polledHoldActive = _holdFired = _holdCancelled = _suppressTrayClick = false;
        _holdClock.Reset();
        _previousLeftDown = _previousRightDown = false;
        _holdSuppressionExpiresUtc = DateTime.MinValue;
    }

    private bool _trayRecoveryPending;
    private int _trayRecoveryAttempts;
    private DateTime _trayRecoveryDueUtc;
    private DateTime _nextTrayHealthCheckUtc;
    private bool _trayRecoverySuspended;

    private void SuspendHoldPolling()
    {
        if (_holdTimer != null) _holdTimer.Stop();
        ResetHoldGesture();
        _trayRecoveryPending = false;
        _trayRecoverySuspended = true;
    }

    private void QueueTrayRecovery()
    {
        if (Environment.HasShutdownStarted || _blockLaunch) return;
        _trayRecoverySuspended = false;
        if (!_trayRecoveryPending)
        {
            _trayRecoveryPending = true; _trayRecoveryAttempts = 0;
            _trayRecoveryDueUtc = DateTime.UtcNow.AddMilliseconds(250);
        }
        // Re-arm the heartbeat after resume; shell recovery itself runs outside
        // Windows' power/session callback and retries while Explorer starts up.
        if (_featureTimer != null) { _featureTimer.Stop(); _featureTimer.Start(); }
    }

    private bool ProcessTrayRecovery(DateTime now, Func<bool> recover)
    {
        if (_trayRecoverySuspended || _blockLaunch || Environment.HasShutdownStarted ||
            !_trayRecoveryPending || now < _trayRecoveryDueUtc) return false;
        if (_trayRecoveryAttempts < 4) _trayRecoveryAttempts++;
        if (recover())
        {
            _trayRecoveryPending = false;
            _nextTrayHealthCheckUtc = now.AddSeconds(30);
        }
        else
        {
            // Keep retrying for slow logins and Explorer restarts, with bounded frequency.
            _trayRecoveryDueUtc = now.AddSeconds(_trayRecoveryAttempts < 4 ? 2 : 30);
        }
        return true;
    }

    // Check registration on the UI thread even when a shell broadcast was missed.
    private void CheckTrayHealth(DateTime now)
    {
        if (_trayRecoverySuspended || _blockLaunch || Environment.HasShutdownStarted ||
            _trayRecoveryPending || now < _nextTrayHealthCheckUtc) return;
        _nextTrayHealthCheckUtc = now.AddSeconds(30);
        // Reflection is used by the existing GetRect helper. If a runtime does not
        // expose these fields, do not repeatedly rebuild a potentially healthy icon.
        if (NotifyWindowField == null || NotifyIdField == null) return;
        Rect rect;
        if (tray != null && !TryGetTrayIconBounds(out rect)) QueueTrayRecovery();
    }

    private bool RecoverTrayResources()
    {
        try
        {
            // Expiry takes precedence over re-acquiring a display request, so
            // waking from hibernation cannot revive an already-ended TAO session.
            if (_temporaryAlwaysOnActive) CheckTemporaryAlwaysOnTrigger();
            if (_temporaryAlwaysOnActive)
            {
                if (!AcquireTemporaryAwakeRequest()) LogSpecialIntegration("TemporaryAlwaysOn", "Could not renew the keep-awake request after resume.");
                if (_temporaryAlwaysOnTimer != null) { _temporaryAlwaysOnTimer.Stop(); _temporaryAlwaysOnTimer.Start(); }
            }
            if (tray != null)
            {
                tray.Visible = false; UpdateTrayIcon(); tray.Visible = true;
            }
            RefreshHoldPolling();
            Rect rect;
            return tray != null && (NotifyWindowField == null || NotifyIdField == null || TryGetTrayIconBounds(out rect));
        }
        catch (Exception ex)
        { LogSpecialIntegration("TrayRecovery", ex.Message); RefreshHoldPolling(); return false; }
    }

    private void CheckTrayHold()
    {
        bool left, right;
        GetLogicalMouseButtons(out left, out right);
        Point point = Cursor.Position;
        // Query the shell only on a new press, not on every idle timer tick.
        bool startsPress = (left && !_previousLeftDown) || (right && !_previousRightDown);
        ObserveTrayButtons(left, right, point, startsPress && IsPointerOverTrayIcon(point));
    }

    // Kept separate from native reads so real press -> hold -> release sequences
    // and Explorer's deferred callbacks can be exercised without switching plans.
    private void ObserveTrayButtons(bool leftDown, bool rightDown, Point point, bool overIcon)
    {
        bool newLeft = leftDown && !_previousLeftDown, newRight = rightDown && !_previousRightDown;
        _previousLeftDown = leftDown; _previousRightDown = rightDown;
        if (_suppressTrayClick && !_polledHoldActive && DateTime.UtcNow >= _holdSuppressionExpiresUtc)
            _suppressTrayClick = false;

        if (_polledHoldActive)
        {
            bool stillPressed = _heldButton == MouseButtons.Left ? leftDown : rightDown;
            if (Math.Abs(point.X - _holdPoint.X) > SystemInformation.DragSize.Width ||
                Math.Abs(point.Y - _holdPoint.Y) > SystemInformation.DragSize.Height) _holdCancelled = true;
            if (!stillPressed) FinishPolledHold();
            else TryFireHold();
            return;
        }

        if (!newLeft && !newRight) return;
        _suppressTrayClick = false;
        if (!overIcon) return;
        MouseButtons button = newLeft ? MouseButtons.Left : MouseButtons.Right;
        char target = button == MouseButtons.Left ? _leftHoldSlot : _rightHoldSlot;
        SlotConfig slot;
        if (target == '\0' || !slots.TryGetValue(target, out slot) || string.IsNullOrEmpty(slot.Guid)) return;
        _heldButton = button; _holdPoint = point;
        _holdFired = _holdCancelled = false;
        _polledHoldActive = true; _holdClock.Restart();
    }

    private void FinishPolledHold()
    {
        if (!_polledHoldActive) return;
        TryFireHold();
        _suppressTrayClick = _holdFired;
        _holdSuppressionExpiresUtc = DateTime.UtcNow.AddSeconds(2);
        _polledHoldActive = false; _heldButton = MouseButtons.None; _holdClock.Reset();
    }

    private void ShowHoldSettingsDialog()
    {
        EnsurePlanList();
        using (Form f = CreateSettingsForm(L("Long-click shortcuts", "Atajos de clic largo"), 570, 338))
        {
            f.Controls.Add(new Label { Left = 16, Top = 16, Width = 530, Height = 50,
                Text = L("Hold to switch to the chosen slot; hold again to return to the previous profile. Each button remembers its own return profile and skips the normal click action.",
                         "Mantén pulsado para cambiar a la ranura elegida; repite para volver al perfil anterior. Cada botón recuerda su propio perfil y omite el clic normal.") });
            var keys = new List<char> { '\0' };
            var labels = new List<string> { L("Disabled", "Desactivado") };
            foreach (var kv in slots) if (IsListedPlan(kv.Value.Guid) || kv.Key == _leftHoldSlot || kv.Key == _rightHoldSlot)
            { keys.Add(kv.Key); labels.Add(kv.Key + ": " + (IsListedPlan(kv.Value.Guid) ? FindPlanName(kv.Value.Guid) : L("Plan unavailable", "Plan no disponible"))); }
            var left = new ComboBox { Left = 126, Top = 86, Width = 270, DropDownStyle = ComboBoxStyle.DropDownList };
            var right = new ComboBox { Left = 126, Top = 144, Width = 270, DropDownStyle = ComboBoxStyle.DropDownList };
            left.Items.AddRange(labels.ToArray()); right.Items.AddRange(labels.ToArray());
            left.SelectedIndex = Math.Max(0, keys.IndexOf(_leftHoldSlot));
            right.SelectedIndex = Math.Max(0, keys.IndexOf(_rightHoldSlot));
            var leftSeconds = new NumericUpDown { Left = 414, Top = 86, Width = 100, Minimum = 0.5M, Maximum = 10, DecimalPlaces = 1, Increment = 0.5M, Value = _leftHoldMilliseconds / 1000M };
            var rightSeconds = new NumericUpDown { Left = 414, Top = 144, Width = 100, Minimum = 0.5M, Maximum = 10, DecimalPlaces = 1, Increment = 0.5M, Value = _rightHoldMilliseconds / 1000M };
            f.Controls.Add(new Label { Left = 16, Top = 89, Width = 104, Text = L("Left hold", "Izquierdo") });
            f.Controls.Add(new Label { Left = 16, Top = 147, Width = 104, Text = L("Right hold", "Derecho") });
            f.Controls.Add(new Label { Left = 414, Top = 62, Width = 100, Text = L("Seconds", "Segundos") });
            left.AccessibleName = L("Left long-click plan", "Plan del clic largo izquierdo");
            right.AccessibleName = L("Right long-click plan", "Plan del clic largo derecho");
            var leftSummary = new Label { Left = 16, Top = 116, Width = 530, Height = 24, AutoEllipsis = true };
            var rightSummary = new Label { Left = 16, Top = 174, Width = 530, Height = 24, AutoEllipsis = true };
            var result = new Label { Left = 16, Top = 224, Width = 530, Height = 42 };
            Action refresh = delegate
            {
                leftSeconds.Enabled = left.SelectedIndex > 0;
                rightSeconds.Enabled = right.SelectedIndex > 0;
                leftSummary.Text = DescribeHoldTarget(left.SelectedItem as string, left.SelectedIndex, leftSeconds.Value);
                rightSummary.Text = DescribeHoldTarget(right.SelectedItem as string, right.SelectedIndex, rightSeconds.Value);
                result.Text = "";
            };
            left.SelectedIndexChanged += delegate { refresh(); }; right.SelectedIndexChanged += delegate { refresh(); };
            leftSeconds.ValueChanged += delegate { refresh(); }; rightSeconds.ValueChanged += delegate { refresh(); };
            refresh();
            f.Controls.AddRange(new Control[] { left, right, leftSeconds, rightSeconds, leftSummary, rightSummary, result });
            var save = new Button { Left = 326, Top = 282, Width = 104, Height = 32, Text = L("Save", "Guardar") };
            var cancel = new Button { Left = 440, Top = 282, Width = 104, Height = 32, Text = L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel };
            save.Click += delegate
            {
                if (!CommitHoldShortcutSettings(keys[left.SelectedIndex], keys[right.SelectedIndex],
                    (int)(leftSeconds.Value * 1000), (int)(rightSeconds.Value * 1000), SaveConfig))
                {
                    result.Text = L("Could not save. Your previous shortcuts are still active. Try again or cancel.",
                        "No se pudo guardar. Siguen activos los atajos anteriores. Intenta de nuevo o cancela.");
                    return;
                }
                RefreshHoldPolling();
                f.DialogResult = DialogResult.OK; f.Close();
            };
            f.Controls.Add(save); f.Controls.Add(cancel); f.AcceptButton = save; f.CancelButton = cancel;
            f.ShowDialog();
        }
    }

    // ---------- Energy Saver: idempotent state reconciliation, no notifications ----------
    private bool? _energyPolicyPending;
    private string _energyReconcilePlanGuid = "";
    private DateTime _nextEnergyReconcileUtc = DateTime.MinValue;

    private static bool IsWindowsEnergySaverOn()
    {
        SystemPowerStatus status;
        return GetSystemPowerStatus(out status) && status.SystemStatusFlag == 1;
    }

    // Invoked only by the single special-mode worker. The helper may need time
    // for UAC/policy processing, so never launch another identical request meanwhile.
    private void RequestEnergyPolicyOnce(bool enable)
    {
        if (IsEnergySaverPolicyEnabled() == enable) { _energyPolicyPending = null; return; }
        if (_energyPolicyPending == enable) return;
        _energyPolicyPending = enable;
        if (!RunElevatedEnergyPolicy(enable))
            LogSpecialIntegration("EnergySaver", "Policy request was canceled or could not start.");
    }

    private void InitializeFeatureTimers()
    {
        _trayMenuHost = new NativeWindow();
        _trayMenuHost.CreateHandle(new CreateParams { Caption = "SwitchPowerTray menu host" });
        _holdTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _holdTimer.Tick += delegate { CheckTrayHold(); };
        RefreshHoldPolling();
        _featureTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _featureTimer.Tick += delegate
        {
            DateTime trayCheckUtc = DateTime.UtcNow;
            CheckTrayHealth(trayCheckUtc);
            ProcessTrayRecovery(trayCheckUtc, RecoverTrayResources);
            if (DateTime.UtcNow < _nextEnergyReconcileUtc) return;
            _nextEnergyReconcileUtc = DateTime.UtcNow.AddSeconds(5);
            if (themeWatcher != null) themeWatcher.EnsureSessionNotifications();
            string current = GetActiveSchemeGuid();
            if (string.IsNullOrEmpty(current)) return;
            if (_temporaryScreenSaverRestorePending)
            {
                if (string.Equals(current, _temporaryScreenSaverBaseGuid, StringComparison.OrdinalIgnoreCase)) EndTemporaryScreenSaverSession();
                else DiscardTemporaryScreenSaverSession();
            }
            if (!string.Equals(current, activeGuid, StringComparison.OrdinalIgnoreCase))
            {
                if (_temporaryAlwaysOnActive) ClearTemporaryAlwaysOnState();
                activeGuid = current; RefreshPlansAndIcon();
                HandleTvTransition(current); ApplyScreenSaverForPlan(current);
            }
            QueueSpecialModeReconcile();
        };
        _featureTimer.Start();
        InitializeScreenSaverSynchronization();
    }

    // ---------- TV / Beamer and exact display configuration restoration ----------
    private static readonly Guid MANAGED_TV = new Guid("73d4f6e8-7c45-460b-94ab-b291dc6105d9");
    private string _tvGuid = "";
    private char _tvSlot;
    private enum TvProjection { KeepCurrent, ExternalOnly, Duplicate, Extend }
    private TvProjection _tvProjection = TvProjection.ExternalOnly;
    private bool _tvModeActive;
    private DisplaySnapshot _savedDisplay;
    private static readonly string DisplayRestorePath = Path.Combine(ConfigDir, "display-restore.txt");

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayLuid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplaySource { public DisplayLuid Adapter; public uint Id, ModeIndex, Status; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayTarget
    {
        public DisplayLuid Adapter; public uint Id, ModeIndex, Technology, Rotation, Scaling;
        public uint RefreshNumerator, RefreshDenominator, ScanLineOrdering;
        public int Available; public uint Status;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPath { public DisplaySource Source; public DisplayTarget Target; public uint Flags; }
    // DISPLAYCONFIG_MODE_INFO is 64 bytes on both architectures; its largest
    // union member is DISPLAYCONFIG_TARGET_MODE (48 bytes). Preserve it verbatim.
    private const int DisplayModeSize = 64;
    private sealed class DisplaySnapshot
    {
        public byte[] Paths, Modes;
        public uint PathCount, ModeCount, QueryFlags;
    }
    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, IntPtr pathArray, ref uint modes, IntPtr modeArray, IntPtr topology);
    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint paths, IntPtr pathArray, uint modes, IntPtr modeArray, uint flags);

    private static bool TryCaptureDisplay(uint flags, out DisplaySnapshot snapshot)
    {
        snapshot = null;
        for (int retry = 0; retry < 3; retry++)
        {
            uint paths, modes;
            if (GetDisplayConfigBufferSizes(flags, out paths, out modes) != 0 || paths == 0) return false;
            int pathSize = Marshal.SizeOf(typeof(DisplayPath));
            if (paths > 4096 || modes > 16384) return false;
            IntPtr pathBuffer = Marshal.AllocHGlobal(checked((int)paths * pathSize));
            IntPtr modeBuffer = Marshal.AllocHGlobal(Math.Max(1, checked((int)modes * DisplayModeSize)));
            try
            {
                int rc = QueryDisplayConfig(flags, ref paths, pathBuffer, ref modes, modeBuffer, IntPtr.Zero);
                if (rc == 122) continue; // topology changed between sizing and query
                if (rc != 0) return false;
                snapshot = new DisplaySnapshot { PathCount = paths, ModeCount = modes, QueryFlags = flags,
                    Paths = new byte[checked((int)paths * pathSize)], Modes = new byte[checked((int)modes * DisplayModeSize)] };
                Marshal.Copy(pathBuffer, snapshot.Paths, 0, snapshot.Paths.Length);
                if (snapshot.Modes.Length > 0) Marshal.Copy(modeBuffer, snapshot.Modes, 0, snapshot.Modes.Length);
                return true;
            }
            finally { Marshal.FreeHGlobal(pathBuffer); Marshal.FreeHGlobal(modeBuffer); }
        }
        return false;
    }

    private static bool HasAvailableExternalDisplay(DisplaySnapshot snapshot)
    {
        if (snapshot == null) return false;
        // Output technology and targetAvailable in the documented PATH_INFO.
        // Internal, LVDS, embedded DisplayPort and embedded UDI are laptop panels.
        int stride = Marshal.SizeOf(typeof(DisplayPath));
        for (int i = 0; i < snapshot.PathCount; i++)
        {
            uint technology = BitConverter.ToUInt32(snapshot.Paths, i * stride + 36);
            int available = BitConverter.ToInt32(snapshot.Paths, i * stride + 60);
            if (available != 0 && technology != 0x80000000 && technology != 6 && technology != 11 && technology != 13) return true;
        }
        return false;
    }

    private bool RestorePreviousDisplay()
    {
        if (_savedDisplay == null) return true;
        DisplaySnapshot snapshot = _savedDisplay;
        IntPtr paths = IntPtr.Zero, modes = IntPtr.Zero;
        try
        {
            paths = Marshal.AllocHGlobal(snapshot.Paths.Length);
            modes = Marshal.AllocHGlobal(Math.Max(1, snapshot.Modes.Length));
            Marshal.Copy(snapshot.Paths, 0, paths, snapshot.Paths.Length);
            if (snapshot.Modes.Length > 0) Marshal.Copy(snapshot.Modes, 0, modes, snapshot.Modes.Length);
            uint awareness = (snapshot.QueryFlags & 0x10) != 0 ? 0x8000U : 0U;
            // Validate first: unplugged displays must not be forcibly reactivated.
            int rc = SetDisplayConfig(snapshot.PathCount, paths, snapshot.ModeCount, modes, 0x40 | 0x20 | awareness);
            if (rc == 0) rc = SetDisplayConfig(snapshot.PathCount, paths, snapshot.ModeCount, modes, 0x80 | 0x20 | awareness);
            if (rc != 0)
            {
                SetProjectionStatus(ProjectionStatus.RestoreFailed, rc);
                LogSpecialIntegration("TVRestore", "Saved display configuration is unavailable; Windows error " + rc);
                return false;
            }
            try { if (File.Exists(DisplayRestorePath)) File.Delete(DisplayRestorePath); }
            catch (Exception ex)
            {
                SetProjectionStatus(ProjectionStatus.RestoreCleanupFailed, 0);
                LogSpecialIntegration("TVRestoreFile", ex.Message);
                return false;
            }
            _savedDisplay = null;
            SetProjectionStatus(ProjectionStatus.Restored, 0);
            return true;
        }
        catch (Exception ex)
        {
            SetProjectionStatus(ProjectionStatus.RestoreFailed, 0);
            LogSpecialIntegration("TVRestore", ex.Message);
            return false;
        }
        finally
        {
            if (paths != IntPtr.Zero) Marshal.FreeHGlobal(paths);
            if (modes != IntPtr.Zero) Marshal.FreeHGlobal(modes);
        }
    }

    private bool IsTvGuid(string guid)
    {
        return !string.IsNullOrEmpty(_tvGuid) && string.Equals(guid, _tvGuid, StringComparison.OrdinalIgnoreCase);
    }

    private enum ProjectionStatus { None, Kept, MonitorCheckFailed, NoExternal, SnapshotFailed, BackupFailed, PendingRestore, Applied, ApplyFailed, ApplyAndRestoreFailed, Restored, RestoreFailed, RestoreCleanupFailed, PreferenceFailed }
    private ProjectionStatus _projectionStatus;
    private int _projectionStatusError;

    private void SetProjectionStatus(ProjectionStatus status, int error)
    {
        _projectionStatus = status;
        _projectionStatusError = error;
    }

    private string ProjectionStatusText()
    {
        string message;
        switch (_projectionStatus)
        {
            case ProjectionStatus.Kept: message = L("Display layout unchanged.", "Disposici\u00f3n de pantallas sin cambios."); break;
            case ProjectionStatus.MonitorCheckFailed: message = L("Projection skipped: could not check for a display.", "Proyecci\u00f3n omitida: no se pudo comprobar la pantalla."); break;
            case ProjectionStatus.NoExternal: message = L("Projection skipped: no external display detected.", "Proyecci\u00f3n omitida: no se detect\u00f3 una pantalla externa."); break;
            case ProjectionStatus.SnapshotFailed: message = L("Projection skipped: could not read the current layout.", "Proyecci\u00f3n omitida: no se pudo leer la disposici\u00f3n actual."); break;
            case ProjectionStatus.BackupFailed: message = L("Projection skipped: could not save the current layout.", "Proyecci\u00f3n omitida: no se pudo guardar la disposici\u00f3n actual."); break;
            case ProjectionStatus.PendingRestore: message = L("Projection skipped: restore the saved layout first.", "Proyecci\u00f3n omitida: restaura primero la disposici\u00f3n guardada."); break;
            case ProjectionStatus.Applied: message = L("Projection applied; previous layout saved.", "Proyecci\u00f3n aplicada; se guard\u00f3 la disposici\u00f3n anterior."); break;
            case ProjectionStatus.ApplyFailed: message = L("Projection failed; previous layout restored.", "Fall\u00f3 la proyecci\u00f3n; se restaur\u00f3 la disposici\u00f3n anterior."); break;
            case ProjectionStatus.ApplyAndRestoreFailed: message = L("Projection and restore did not complete. Backup kept.", "No se complet\u00f3 la proyecci\u00f3n ni la restauraci\u00f3n. Respaldo conservado."); break;
            case ProjectionStatus.Restored: message = L("Previous display layout restored.", "Se restaur\u00f3 la disposici\u00f3n anterior."); break;
            case ProjectionStatus.RestoreFailed: message = L("Restore failed. Reconnect the displays and retry.", "Fall\u00f3 la restauraci\u00f3n. Reconecta las pantallas y vuelve a intentar."); break;
            case ProjectionStatus.RestoreCleanupFailed: message = L("Layout restored, but the backup could not be removed.", "Disposici\u00f3n restaurada, pero no se pudo quitar el respaldo."); break;
            case ProjectionStatus.PreferenceFailed: message = L("Could not save the projection preference.", "No se pudo guardar la preferencia de proyecci\u00f3n."); break;
            default: message = _savedDisplay != null
                ? L("A previous display layout is available to restore.", "Hay una disposici\u00f3n anterior guardada para restaurar.")
                : L("No projection change recorded.", "No se ha registrado ning\u00fan cambio de proyecci\u00f3n."); break;
        }
        return _projectionStatusError == 0 ? message : message + " (" + _projectionStatusError.ToString(CultureInfo.InvariantCulture) + ")";
    }

    private void HandleTvTransition(string guid)
    {
        bool tv = IsTvGuid(guid);
        if (tv == _tvModeActive) return;
        _tvModeActive = tv;
        if (!tv) { RestorePreviousDisplay(); return; }
        if (_tvProjection == TvProjection.KeepCurrent) { SetProjectionStatus(ProjectionStatus.Kept, 0); return; }
        // A failed restore remains available for manual retry; never overwrite it.
        if (_savedDisplay != null) { SetProjectionStatus(ProjectionStatus.PendingRestore, 0); return; }
        DisplaySnapshot available, before;
        if (!TryCaptureDisplay(1, out available)) { SetProjectionStatus(ProjectionStatus.MonitorCheckFailed, 0); return; }
        if (!HasAvailableExternalDisplay(available)) { SetProjectionStatus(ProjectionStatus.NoExternal, 0); return; }
        if (!TryCaptureDisplay(2 | 0x10, out before) && !TryCaptureDisplay(2, out before))
        { SetProjectionStatus(ProjectionStatus.SnapshotFailed, 0); return; }
        uint topology = _tvProjection == TvProjection.ExternalOnly ? 8U : (_tvProjection == TvProjection.Duplicate ? 2U : 4U);
        // Persist before changing topology so an interrupted app can restore it.
        if (!SaveDisplaySnapshot(before)) { SetProjectionStatus(ProjectionStatus.BackupFailed, 0); return; }
        _savedDisplay = before;
        int rc;
        try { rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, 0x80 | topology); }
        catch (Exception ex)
        {
            LogSpecialIntegration("TVProjection", ex.Message);
            bool restored = RestorePreviousDisplay();
            SetProjectionStatus(restored ? ProjectionStatus.ApplyFailed : ProjectionStatus.ApplyAndRestoreFailed, 0);
            return;
        }
        if (rc == 0) SetProjectionStatus(ProjectionStatus.Applied, 0);
        else
        {
            bool restored = RestorePreviousDisplay();
            SetProjectionStatus(restored ? ProjectionStatus.ApplyFailed : ProjectionStatus.ApplyAndRestoreFailed, rc);
            LogSpecialIntegration("TVProjection", "Windows error " + rc);
        }
    }

    private void TestScreenReleaseChanges(Action<string, bool> check)
    {
        check("All screen saver plans confirm only when individual settings exist", NeedsScreenSaverScopeConfirmation(true, 1) &&
            !NeedsScreenSaverScopeConfirmation(true, 0) && !NeedsScreenSaverScopeConfirmation(false, 2));
        ProjectionStatus previous = _projectionStatus;
        int lastError = _projectionStatusError;
        UiLanguage previousLanguage = uiLanguage;
        try
        {
            foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Spanish })
            {
                uiLanguage = language;
                SetProjectionStatus(ProjectionStatus.NoExternal, 0);
                string noExternal = ProjectionStatusText();
                SetProjectionStatus(ProjectionStatus.RestoreFailed, 87);
                string restoreFailure = ProjectionStatusText();
                check(language + " projection distinguishes absent display and restore failure",
                    noExternal.IndexOf(language == UiLanguage.English ? "no external display" : "no se detect\u00f3", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    restoreFailure.EndsWith("(87)", StringComparison.Ordinal) &&
                    restoreFailure.IndexOf(language == UiLanguage.English ? "Reconnect" : "Reconecta", StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }
        finally { uiLanguage = previousLanguage; SetProjectionStatus(previous, lastError); }
    }

    private bool SaveDisplaySnapshot(DisplaySnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            WriteAllLinesAtomic(DisplayRestorePath, new[] { snapshot.PathCount.ToString(CultureInfo.InvariantCulture),
                snapshot.ModeCount.ToString(CultureInfo.InvariantCulture), snapshot.QueryFlags.ToString(CultureInfo.InvariantCulture),
                Convert.ToBase64String(snapshot.Paths), Convert.ToBase64String(snapshot.Modes) });
            return true;
        }
        catch (Exception ex) { LogSpecialIntegration("TVSaveDisplay", ex.Message); return false; }
    }

    private void LoadSavedDisplaySnapshot()
    {
        try
        {
            if (!File.Exists(DisplayRestorePath)) return;
            string[] values = File.ReadAllLines(DisplayRestorePath);
            if (values.Length != 5) return;
            uint paths, modes, flags;
            if (!uint.TryParse(values[0], out paths) || !uint.TryParse(values[1], out modes) || !uint.TryParse(values[2], out flags) ||
                paths == 0 || paths > 4096 || modes > 16384 || (flags != 2 && flags != 18)) return;
            byte[] pathBytes = Convert.FromBase64String(values[3]), modeBytes = Convert.FromBase64String(values[4]);
            if (pathBytes.Length != paths * Marshal.SizeOf(typeof(DisplayPath)) || modeBytes.Length != modes * DisplayModeSize) return;
            _savedDisplay = new DisplaySnapshot { Paths = pathBytes, Modes = modeBytes, PathCount = paths, ModeCount = modes, QueryFlags = flags };
            if (IsTvGuid(GetActiveSchemeGuid())) _tvModeActive = true;
            else RestorePreviousDisplay();
        }
        catch (Exception ex) { LogSpecialIntegration("TVLoadDisplay", ex.Message); }
    }

    private void EnsureTvProfile(string balancedGuid)
    {
        _tvGuid = EnsureManagedPlan("TV / Beamer", MANAGED_TV, Guid.Parse(balancedGuid),
            "TV, projector and connected wireless-display playback; lid-safe, no idle sleep or hibernate.", ConfigureTvPlan);
        if (string.IsNullOrEmpty(_tvGuid)) return;
        if (_tvSlot < 'G' || _tvSlot > 'Z')
        {
            // Existing G-Z custom slots remain untouched.
            foreach (var kv in slots)
                if (kv.Key > 'F' && string.Equals(kv.Value.Guid, _tvGuid, StringComparison.OrdinalIgnoreCase)) { _tvSlot = kv.Key; break; }
            if (_tvSlot == '\0') _tvSlot = GetNextSlotLetter();
        }
        if (_tvSlot == '\0') return;
        if (!slots.ContainsKey(_tvSlot)) slots[_tvSlot] = new SlotConfig { Key = _tvSlot };
        AssignManagedSchemeToSlot(_tvSlot, _tvGuid);
    }

    private void ConfigureTvPlan(Guid scheme)
    {
        foreach (bool ac in new[] { true, false })
        {
            SetPlanValue(scheme, SUB_BUTTONS, SET_LID, ac, 0);
            SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOIDLE, ac, 0);
            SetPlanValue(scheme, SUB_VIDEO, SET_VIDEOCONLOCK, ac, 0);
            SetPlanValue(scheme, SUB_SLEEP, SET_SLEEPIDLE, ac, 0);
            SetPlanValue(scheme, SUB_SLEEP, SET_HIBERNATEIDLE, ac, 0);
            SetPlanValue(scheme, SUB_SLEEP, SET_UNATTENDSLEEP, ac, 0);
        }
        // Balanced CPU behavior is inherited, rather than forcing maximum clocks.
    }

    private ToolStripMenuItem BuildTvSettingsMenu()
    {
        var root = new ToolStripMenuItem(L("TV / Beamer display", "Pantalla TV / Proyector"));
        root.DropDownOpening += delegate
        {
            DisposeMenuItems(root);
            var state = new ToolStripMenuItem(ProjectionStatusText()) { Enabled = false, Name = "ProjectionStatus" };
            root.DropDownItems.Add(state);
            root.DropDownItems.Add(new ToolStripSeparator());
            string[] labels = { L("Keep current display configuration", "Conservar configuración actual"),
                L("Second screen only", "Solo segunda pantalla"), L("Duplicate", "Duplicar"), L("Extend", "Extender") };
            for (int i = 0; i < labels.Length; i++)
            {
                TvProjection option = (TvProjection)i;
                var item = new ToolStripMenuItem(labels[i]) { Checked = _tvProjection == option, Tag = option };
                item.Click += delegate
                {
                    if (_tvModeActive && !RestorePreviousDisplay()) { state.Text = ProjectionStatusText(); return; }
                    TvProjection previous = _tvProjection;
                    _tvProjection = option;
                    if (!SaveConfig())
                    {
                        _tvProjection = previous;
                        if (_tvModeActive) { _tvModeActive = false; HandleTvTransition(GetActiveSchemeGuid()); }
                        SetProjectionStatus(ProjectionStatus.PreferenceFailed, 0);
                        state.Text = ProjectionStatusText();
                        return;
                    }
                    _tvModeActive = false; HandleTvTransition(GetActiveSchemeGuid());
                    foreach (ToolStripItem entry in root.DropDownItems)
                    {
                        var mode = entry as ToolStripMenuItem;
                        if (mode != null && mode.Tag is TvProjection) mode.Checked = (TvProjection)mode.Tag == _tvProjection;
                        if (mode != null && mode.Name == "RestoreProjection") mode.Enabled = _savedDisplay != null;
                    }
                    state.Text = ProjectionStatusText();
                };
                root.DropDownItems.Add(item);
            }
            root.DropDownItems.Add(new ToolStripSeparator());
            root.DropDownItems.Add(new ToolStripMenuItem(L("Restore previous display configuration", "Restaurar configuración anterior"), null,
                delegate { RestorePreviousDisplay(); state.Text = ProjectionStatusText(); var restore = root.DropDownItems["RestoreProjection"]; if (restore != null) restore.Enabled = _savedDisplay != null; }) { Name = "RestoreProjection", Enabled = _savedDisplay != null });
            root.DropDownItems.Add(new ToolStripMenuItem(L("Open Windows projection options…", "Abrir opciones de proyección de Windows…"), null,
                delegate { CloseContextMenu(); Process.Start(Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe")); }));
        };
        return root;
    }

    // ---------- Screen savers: Windows synchronization and per-plan overrides ----------
    private sealed class ScreenSaverConfig
    {
        public bool Enabled;
        public string Path = "";
        public int Seconds = 600;
        public ScreenSaverConfig Copy() { return new ScreenSaverConfig { Enabled = Enabled, Path = Path, Seconds = Seconds }; }
    }
    private ScreenSaverConfig _screenSaverFallback, _screenSaverAll;
    private readonly Dictionary<string, ScreenSaverConfig> _planScreenSavers = new Dictionary<string, ScreenSaverConfig>(StringComparer.OrdinalIgnoreCase);
    private string _observedScreenSaverSignature;
    private bool _writingScreenSaver, _screenSaverSyncQueued;
    private DateTime _screenSaverSyncDueUtc;
    private System.Windows.Forms.Timer _screenSaverSyncTimer;
    private Action<ScreenSaverConfig> _screenSaverDialogChanged;
    private Process _windowsScreenSaverProcess;
    private ScreenSaverConfig _nativeScreenSaverRefresh;
    private DateTime _nativeScreenSaverRefreshUntil;
    private const string DesktopSettingsKey = @"Control Panel\Desktop";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int LoadString(IntPtr module, uint id, StringBuilder text, int length);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    private static string NormalizeScreenSaverPath(string path)
    {
        path = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"'));
        if (path.Length == 0) return "";
        try
        {
            var buffer = new StringBuilder(1024);
            uint length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
            if (length > 0 && length < buffer.Capacity) path = buffer.ToString();
            return Path.GetFullPath(path);
        }
        catch { return path; }
    }

    private static string ScreenSaverSignature(ScreenSaverConfig config)
    {
        return (config.Enabled ? "1" : "0") + "|" + config.Seconds.ToString(CultureInfo.InvariantCulture) + "|" +
            NormalizeScreenSaverPath(config.Path).ToUpperInvariant();
    }

    private static ScreenSaverConfig ReadWindowsScreenSaver()
    {
        var config = new ScreenSaverConfig();
        int active = 0, timeout = 600;
        if (!GetSystemParameter(SPI_GETSCREENSAVEACTIVE, 0, ref active, 0) ||
            !GetSystemParameter(SPI_GETSCREENSAVETIMEOUT, 0, ref timeout, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read Windows screen saver settings.");
        config.Enabled = active != 0; config.Seconds = Math.Max(60, timeout);
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(DesktopSettingsKey))
            if (key != null) config.Path = NormalizeScreenSaverPath(Convert.ToString(key.GetValue("SCRNSAVE.EXE", ""), CultureInfo.InvariantCulture));
        return config;
    }

    private ScreenSaverConfig ScreenSaverForPlan(string guid)
    {
        ScreenSaverConfig specific;
        if (!string.IsNullOrEmpty(guid) && _planScreenSavers.TryGetValue(guid, out specific)) return specific;
        return _screenSaverAll ?? _screenSaverFallback;
    }

    private bool WriteWindowsScreenSaver(ScreenSaverConfig config)
    {
        // Automatic profile restoration is deferred by ApplyScreenSaverForPlan.
        // Other writes must wait for wake as well, so no app path enables a saver
        // while its monitor-off guard is active.
        if (_screenSaverDisplayOffGuard && !_screenSaverDisplayOffRestoring) return false;
        if (config.Enabled && (!File.Exists(config.Path) || !string.Equals(Path.GetExtension(config.Path), ".scr", StringComparison.OrdinalIgnoreCase))) return false;
        ScreenSaverConfig previous;
        try { previous = ReadWindowsScreenSaver(); }
        catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); return false; }
        _writingScreenSaver = true;
        try
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(DesktopSettingsKey))
                {
                    if (key == null) return false;
                    if (!string.IsNullOrEmpty(config.Path)) key.SetValue("SCRNSAVE.EXE", NormalizeScreenSaverPath(config.Path), RegistryValueKind.String);
                    else key.DeleteValue("SCRNSAVE.EXE", false);
                }
                bool timeoutOk = SystemParametersInfo(SPI_SETSCREENSAVETIMEOUT, (uint)config.Seconds, IntPtr.Zero, 3);
                bool activeOk = SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, config.Enabled ? 1U : 0U, IntPtr.Zero, 3);
                if (timeoutOk && activeOk && ScreenSaverSignature(ReadWindowsScreenSaver()) == ScreenSaverSignature(config)) return true;
                LogSpecialIntegration("ScreenSaver", "Windows rejected settings (policy may control the screen saver).");
            }
            catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); }
            // Never leave a partially applied configuration after a rejected update.
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(DesktopSettingsKey))
                {
                    if (string.IsNullOrEmpty(previous.Path)) key.DeleteValue("SCRNSAVE.EXE", false);
                    else key.SetValue("SCRNSAVE.EXE", previous.Path, RegistryValueKind.String);
                }
                SystemParametersInfo(SPI_SETSCREENSAVETIMEOUT, (uint)previous.Seconds, IntPtr.Zero, 3);
                SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, previous.Enabled ? 1U : 0U, IntPtr.Zero, 3);
            }
            catch { }
            return false;
        }
        finally
        {
            try { _observedScreenSaverSignature = ScreenSaverSignature(ReadWindowsScreenSaver()); }
            catch { }
            _writingScreenSaver = false;
        }
    }

    private void ApplyScreenSaverForPlan(string guid)
    {
        ScreenSaverConfig config = ScreenSaverForPlan(guid);
        if (DeferScreenSaverProfileWhileDisplayOff(guid, config)) return;
        if (config == null) return;
        try
        {
            string signature = ScreenSaverSignature(config);
            if (ScreenSaverSignature(ReadWindowsScreenSaver()) != signature && !WriteWindowsScreenSaver(config)) return;
            _observedScreenSaverSignature = signature;
            QueueNativeScreenSaverRefresh(config);
        }
        catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); }
    }

    // System notifications are coalesced so the path, timeout and active flag are read together.
    private void QueueScreenSaverSynchronization()
    {
        if (_writingScreenSaver || _screenSaverSyncQueued || _syncControl == null || _syncControl.IsDisposed) return;
        _screenSaverSyncQueued = true;
        try
        {
            _syncControl.BeginInvoke(new Action(delegate
            {
                _screenSaverSyncQueued = false;
                _screenSaverSyncDueUtc = DateTime.UtcNow.AddMilliseconds(150);
            }));
        }
        catch { _screenSaverSyncQueued = false; }
    }

    private void InitializeScreenSaverSynchronization()
    {
        try { _observedScreenSaverSignature = ScreenSaverSignature(ReadWindowsScreenSaver()); } catch { }
        _screenSaverSyncTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _screenSaverSyncTimer.Tick += delegate { CheckScreenSaverDisplayOffWake(); SynchronizeWindowsScreenSaver(); RefreshNativeScreenSaverDialog(); };
        _screenSaverSyncTimer.Start();
    }

    private void SynchronizeWindowsScreenSaver()
    {
        if (_writingScreenSaver || DateTime.UtcNow < _screenSaverSyncDueUtc) return;
        try
        {
            ScreenSaverConfig current = ReadWindowsScreenSaver();
            string guid = GetActiveSchemeGuid();
            if (AcceptWindowsScreenSaverChange(current, guid)) SaveConfig();
            if (_screenSaverDisplayOffGuard && !_screenSaverDisplayOffWakeSeen && current.Enabled)
                SetWindowsScreenSaverRuntimeEnabled(false);
        }
        catch (Exception ex) { LogSpecialIntegration("ScreenSaver", ex.Message); }
    }

    private bool AcceptWindowsScreenSaverChange(ScreenSaverConfig current, string guid)
    {
        string signature = ScreenSaverSignature(current);
        if (_observedScreenSaverSignature == null) { _observedScreenSaverSignature = signature; return false; }
        if (signature == _observedScreenSaverSignature) return false;
        // A pending plan transition must apply its own profile before importing changes.
        if (!string.Equals(guid, activeGuid, StringComparison.OrdinalIgnoreCase)) return false;
        // The off display still has the preceding profile's runtime settings.
        // Do not import them into a profile whose application is deferred.
        if (_screenSaverDisplayOffGuard && _screenSaverDisplayOffDeferredProfile != null)
        { _observedScreenSaverSignature = signature; return false; }
        _observedScreenSaverSignature = signature;
        ScreenSaverConfig stored = ScreenSaverChoiceForPersistence(current, guid);
        if (_screenSaverDialogChanged != null) { _screenSaverDialogChanged(current); return false; }
        return ImportWindowsScreenSaver(stored, guid);
    }

    private bool ImportWindowsScreenSaver(ScreenSaverConfig current, string guid)
    {
        // Preserve scope: editing Windows updates the profile currently controlling it.
        ScreenSaverConfig existing;
        if (!string.IsNullOrEmpty(guid) && _planScreenSavers.TryGetValue(guid, out existing))
        {
            if (ScreenSaverSignature(existing) == ScreenSaverSignature(current)) return false;
            _planScreenSavers[guid] = current.Copy();
        }
        else if (_screenSaverAll != null)
        {
            if (ScreenSaverSignature(_screenSaverAll) == ScreenSaverSignature(current)) return false;
            _screenSaverAll = current.Copy();
        }
        else if (_screenSaverFallback != null)
        {
            if (ScreenSaverSignature(_screenSaverFallback) == ScreenSaverSignature(current)) return false;
            _screenSaverFallback = current.Copy();
        }
        else return false; // Observing an unconfigured install never creates overrides.
        return true;
    }

    private bool StoreScreenSaverChoice(ScreenSaverConfig choice, string guid, bool allPlans, ScreenSaverConfig baseline)
    {
        if (!allPlans && string.IsNullOrEmpty(guid)) return false;
        bool changed = _screenSaverFallback == null;
        if (_screenSaverFallback == null) _screenSaverFallback = baseline.Copy();
        string signature = ScreenSaverSignature(choice);
        if (allPlans)
        {
            changed |= _screenSaverAll == null || ScreenSaverSignature(_screenSaverAll) != signature || _planScreenSavers.Count != 0;
            _screenSaverAll = choice.Copy(); _planScreenSavers.Clear();
        }
        else
        {
            ScreenSaverConfig existing;
            changed |= !_planScreenSavers.TryGetValue(guid, out existing) || ScreenSaverSignature(existing) != signature;
            _planScreenSavers[guid] = choice.Copy();
        }
        return changed;
    }

    private static List<string> FindInstalledScreenSavers()
    {
        var paths = new List<string>();
        string[] folders = { Environment.SystemDirectory, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64"), Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
        foreach (string folder in folders)
        {
            try
            {
                foreach (string file in Directory.GetFiles(folder, "*.scr"))
                {
                    string normalized = NormalizeScreenSaverPath(file);
                    if (!paths.Exists(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase))) paths.Add(normalized);
                }
            }
            catch { }
        }
        try
        {
            ScreenSaverConfig current = ReadWindowsScreenSaver();
            if (File.Exists(current.Path) && !paths.Exists(x => string.Equals(x, current.Path, StringComparison.OrdinalIgnoreCase))) paths.Add(current.Path);
        }
        catch { }
        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return paths;
    }

    private static string ScreenSaverDisplayName(string path)
    {
        // Read the description as data; never execute third-party screen savers.
        IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 0x22); // DATAFILE | IMAGE_RESOURCE
        try
        {
            if (module != IntPtr.Zero)
            {
                var text = new StringBuilder(512);
                if (LoadString(module, 1, text, text.Capacity) > 0) return text.ToString();
            }
        }
        finally { if (module != IntPtr.Zero) FreeLibrary(module); }
        return Path.GetFileNameWithoutExtension(path);
    }

    private ToolStripMenuItem BuildScreenSaverMenu()
    {
        var root = new ToolStripMenuItem(L("Screen saver", "Protector de pantalla"));
        root.DropDownOpening += delegate
        {
            DisposeMenuItems(root);
            ScreenSaverConfig current;
            try { current = ReadWindowsScreenSaver(); } catch { current = new ScreenSaverConfig(); }
            root.DropDownItems.Add(new ToolStripMenuItem(L("On…", "Activar…"), null,
                delegate { CloseContextMenu(); ShowScreenSaverDialog(true); }) { Checked = current.Enabled });
            root.DropDownItems.Add(new ToolStripMenuItem(L("Off…", "Desactivar…"), null,
                delegate { CloseContextMenu(); ShowScreenSaverDialog(false); }) { Checked = !current.Enabled });
            root.DropDownItems.Add(new ToolStripMenuItem(L("Configure…", "Configurar…"), null,
                delegate { CloseContextMenu(); ShowScreenSaverDialog(null); }));
        };
        return root;
    }

    private static bool NeedsScreenSaverScopeConfirmation(bool allPlans, int individualCount)
    {
        return allPlans && individualCount > 0;
    }

    // Changes in this dialog are a draft until Apply succeeds.
    private void ShowScreenSaverDialog(bool? enabled)
    {
        CheckScreenSaverDisplayOffWake();
        SynchronizeWindowsScreenSaver();
        string guid = GetActiveSchemeGuid();
        ScreenSaverConfig current;
        try { current = ReadWindowsScreenSaver(); }
        catch (Exception ex)
        {
            MessageBox.Show(L("Cannot read Windows screen saver settings: ", "No se pueden leer los ajustes de Windows: ") + ex.Message);
            return;
        }
        using (Form f = CreateSettingsForm(L("Screen saver settings", "Protector de pantalla"), 620, 450))
        {
            bool updating = true, dirty = false;
            var enable = new CheckBox { Name = "ScreenSaverEnabled", Left = 16, Top = 58, Width = 584,
                Text = L("Enable screen saver", "Activar protector de pantalla") };
            var list = new ComboBox { Name = "ScreenSaverList", Left = 16, Top = 110, Width = 584,
                DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 680, AccessibleName = L("Installed screen saver", "Protector instalado") };
            var windows = new Button { Name = "WindowsScreenSaverSettings", Left = 16, Top = 146, Width = 584, Height = 32,
                Text = L("Open Windows Screen Saver Settings\u2026", "Abrir los ajustes del protector de Windows\u2026") };
            var minutes = new NumericUpDown { Name = "ScreenSaverMinutes", Left = 330, Top = 192, Width = 120,
                Minimum = 1, Maximum = 9999, DecimalPlaces = 2, AccessibleName = L("Activate after (minutes)", "Activar despu\u00e9s de (minutos)") };
            var scope = new Panel { Left = 16, Top = 234, Width = 584, Height = 67 };
            var thisPlan = new RadioButton { Name = "ScreenSaverCurrentPlan", Left = 0, Top = 0, Width = 584,
                Text = L("Current power plan only", "Solo el plan de energ\u00eda actual") };
            var allPlans = new RadioButton { Name = "ScreenSaverAllPlans", Left = 0, Top = 32, Width = 584,
                Text = L("All power plans", "Todos los planes de energ\u00eda") };
            scope.Controls.AddRange(new Control[] { thisPlan, allPlans });
            var status = new Label { Name = "ScreenSaverStatus", Left = 16, Top = 307, Width = 584, Height = 48,
                Text = L("Changes in this window only take effect when you click Apply.", "Los cambios de esta ventana solo se aplican al pulsar Aplicar.") };
            var apply = new Button { Name = "ScreenSaverApply", Left = 380, Top = 402, Width = 104, Height = 32, Text = L("Apply", "Aplicar") };
            var cancel = new Button { Name = "ScreenSaverCancel", Left = 496, Top = 402, Width = 104, Height = 32,
                Text = L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel };
            f.Controls.AddRange(new Control[] {
                new Label { Left = 16, Top = 16, Width = 584, Height = 35, Text = L("Current power plan: ", "Plan actual: ") + FindPlanName(guid) },
                enable, new Label { Left = 16, Top = 86, Width = 584, Text = L("Installed screen saver", "Protector instalado") }, list, windows,
                new Label { Left = 16, Top = 195, Width = 305, Text = L("Activate after (minutes)", "Activar despu\u00e9s de (minutos)") },
                minutes, scope, status,
                new Label { Left = 16, Top = 361, Width = 584, Height = 26, Text = L("Windows lock/password settings are not changed.",
                    "No se modifican los ajustes de bloqueo o contrase\u00f1a de Windows.") }, apply, cancel });
            var files = FindInstalledScreenSavers();
            Action<bool?> populate = delegate(bool? initial)
            {
                updating = true;
                try
                {
                    if (!string.IsNullOrEmpty(current.Path) && !files.Exists(x => string.Equals(x, current.Path, StringComparison.OrdinalIgnoreCase))) files.Add(current.Path);
                    list.Items.Clear();
                    foreach (string file in files) list.Items.Add(ScreenSaverDisplayName(file) + " - " + file);
                    list.SelectedIndex = files.FindIndex(x => string.Equals(x, current.Path, StringComparison.OrdinalIgnoreCase));
                    enable.Checked = initial ?? current.Enabled;
                    minutes.Value = Math.Max(1, Math.Min(9999, current.Seconds / 60M));
                    allPlans.Checked = _screenSaverAll != null && !_planScreenSavers.ContainsKey(guid ?? "");
                    thisPlan.Checked = !allPlans.Checked;
                    list.Enabled = minutes.Enabled = enable.Checked;
                    dirty = enable.Checked != current.Enabled;
                    apply.Enabled = dirty;
                }
                finally { updating = false; }
            };
            Action draftChanged = delegate
            {
                if (updating) return;
                list.Enabled = minutes.Enabled = enable.Checked;
                dirty = true;
                apply.Enabled = true;
            };
            enable.CheckedChanged += delegate { draftChanged(); };
            list.SelectedIndexChanged += delegate { draftChanged(); };
            minutes.ValueChanged += delegate { draftChanged(); };
            thisPlan.CheckedChanged += delegate { draftChanged(); };
            allPlans.CheckedChanged += delegate { draftChanged(); };
            windows.Click += delegate { OpenWindowsScreenSaverSettings(f); };
            apply.Click += delegate
            {
                if (updating || !dirty) return;
                if (string.IsNullOrEmpty(guid) || !string.Equals(guid, GetActiveSchemeGuid(), StringComparison.OrdinalIgnoreCase))
                {
                    status.Text = L("The active power plan changed. Close and reopen these settings.", "El plan activo cambi\u00f3. Cierra y vuelve a abrir estos ajustes.");
                    return;
                }
                var choice = new ScreenSaverConfig { Enabled = enable.Checked, Path = list.SelectedIndex >= 0 ? files[list.SelectedIndex] : current.Path,
                    Seconds = (int)Math.Round(minutes.Value * 60M) };
                if (choice.Enabled && (!File.Exists(choice.Path) || !string.Equals(Path.GetExtension(choice.Path), ".scr", StringComparison.OrdinalIgnoreCase)))
                {
                    status.Text = L("Select an installed screen saver first.", "Selecciona primero un protector instalado.");
                    return;
                }
                if (NeedsScreenSaverScopeConfirmation(allPlans.Checked, _planScreenSavers.Count) &&
                    MessageBox.Show(f, L("Replace the individual screen saver settings for all power plans?",
                        "\u00bfReemplazar los ajustes individuales del protector de todos los planes?"),
                        L("Replace individual settings?", "\u00bfReemplazar ajustes individuales?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                ScreenSaverConfig previousWindows = null;
                var previousIndividual = new Dictionary<string, ScreenSaverConfig>(_planScreenSavers, StringComparer.OrdinalIgnoreCase);
                ScreenSaverConfig previousAll = _screenSaverAll, previousFallback = _screenSaverFallback;
                bool windowsChanged = false, preferencesChanged = false;
                try
                {
                    if (!string.Equals(guid, GetActiveSchemeGuid(), StringComparison.OrdinalIgnoreCase))
                    {
                        status.Text = L("The active power plan changed. Close and reopen these settings.", "El plan activo cambi\u00f3. Cierra y vuelve a abrir estos ajustes.");
                        return;
                    }
                    previousWindows = ReadWindowsScreenSaver();
                    if (ScreenSaverSignature(previousWindows) != ScreenSaverSignature(choice))
                    {
                        if (!WriteWindowsScreenSaver(choice))
                        {
                            status.Text = L("Windows rejected these settings. Check the screen saver and Windows policy.", "Windows rechaz\u00f3 los ajustes. Revisa el protector y la directiva de Windows.");
                            return;
                        }
                        windowsChanged = true;
                    }
                    current = ReadWindowsScreenSaver();
                    _observedScreenSaverSignature = ScreenSaverSignature(current);
                    ScreenSaverConfig baseline = _temporaryScreenSaverSessionActive &&
                        string.Equals(guid, _temporaryScreenSaverBaseGuid, StringComparison.OrdinalIgnoreCase) && _temporaryScreenSaverRestore != null
                        ? _temporaryScreenSaverRestore.Copy() : previousWindows.Copy();
                    preferencesChanged = true;
                    if (StoreScreenSaverChoice(ScreenSaverChoiceForPersistence(current, guid), guid, allPlans.Checked, baseline) && !SaveConfig())
                        throw new IOException("Switch Power Plan configuration was not saved.");
                }
                catch (Exception ex)
                {
                    if (preferencesChanged) RestoreScreenSaverPreferences(previousAll, previousFallback, previousIndividual);
                    bool restored = !windowsChanged || WriteWindowsScreenSaver(previousWindows);
                    if (previousWindows != null && restored) current = previousWindows;
                    status.Text = restored
                        ? L("Could not save. No changes were kept. Try again.", "No se pudo guardar. No se conservaron los cambios. Intenta de nuevo.")
                        : L("Could not save or restore Windows settings. Reopen this window to check the current values.", "No se pudo guardar ni restaurar Windows. Vuelve a abrir esta ventana para revisar los valores.");
                    LogSpecialIntegration("ScreenSaverApply", ex.Message);
                    return;
                }
                QueueNativeScreenSaverRefresh(current);
                RefreshNativeScreenSaverDialog();
                f.DialogResult = DialogResult.OK;
            };
            populate(enabled);
            f.AcceptButton = apply; f.CancelButton = cancel;
            _screenSaverDialogChanged = delegate(ScreenSaverConfig external)
            {
                string now = GetActiveSchemeGuid();
                // A separate Apply in Windows uses the saved scope, not this draft's radio buttons.
                var previousIndividual = new Dictionary<string, ScreenSaverConfig>(_planScreenSavers, StringComparer.OrdinalIgnoreCase);
                ScreenSaverConfig previousAll = _screenSaverAll, previousFallback = _screenSaverFallback;
                bool saved = !ImportWindowsScreenSaver(ScreenSaverChoiceForPersistence(external, now), now) || SaveConfig();
                if (!saved) RestoreScreenSaverPreferences(previousAll, previousFallback, previousIndividual);
                if (!string.Equals(guid, now, StringComparison.OrdinalIgnoreCase))
                {
                    status.Text = L("The active power plan changed. Close and reopen these settings.", "El plan activo cambi\u00f3. Cierra y vuelve a abrir estos ajustes.");
                    return;
                }
                current = external.Copy();
                if (!dirty) populate(null);
                status.Text = !saved
                    ? L("Windows settings changed, but the plan preference could not be saved.", "Windows cambi\u00f3, pero no se pudo guardar la preferencia del plan.")
                    : dirty ? L("Windows settings changed. Your draft here was kept and has not been applied.", "Windows cambi\u00f3. Tu borrador se conserva y a\u00fan no se ha aplicado.")
                    : L("Updated from Windows Screen Saver Settings.", "Actualizado desde los ajustes del protector de Windows.");
            };
            try { f.ShowDialog(); }
            finally { _screenSaverDialogChanged = null; }
        }
    }

    private void RestoreScreenSaverPreferences(ScreenSaverConfig all, ScreenSaverConfig fallback, Dictionary<string, ScreenSaverConfig> individual)
    {
        _screenSaverAll = all; _screenSaverFallback = fallback;
        _planScreenSavers.Clear();
        foreach (var pair in individual) _planScreenSavers.Add(pair.Key, pair.Value);
    }

    private IntPtr FindWindowsScreenSaverDialog()
    {
        int pid = 0;
        try { if (_windowsScreenSaverProcess != null && !_windowsScreenSaverProcess.HasExited) pid = _windowsScreenSaverProcess.Id; }
        catch { }
        IntPtr found = IntPtr.Zero;
        var examined = new HashSet<uint>();
        EnumWindows(delegate(IntPtr window, IntPtr unused)
        {
            if (!IsWindowVisible(window)) return true;
            var name = new StringBuilder(128); GetClassName(window, name, name.Capacity);
            if (name.ToString() != "#32770") return true;
            IntPtr combo, edit;
            if (!FindScreenSaverPageControls(window, out combo, out edit)) return true;
            uint processId; GetWindowThreadProcessId(window, out processId);
            if (processId == pid) { found = window; return false; }
            if (pid != 0 || !examined.Add(processId)) return true;
            // Also find a native screen-saver page opened independently through Windows.
            // Require its Control Panel module as well as the expected controls and dialog class.
            Process candidate = null;
            try
            {
                candidate = Process.GetProcessById((int)processId);
                if (!string.Equals(candidate.ProcessName, "rundll32", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(candidate.ProcessName, "control", StringComparison.OrdinalIgnoreCase)) return true;
                foreach (ProcessModule module in candidate.Modules)
                {
                    if (!string.Equals(module.ModuleName, "desk.cpl", StringComparison.OrdinalIgnoreCase)) continue;
                    if (_windowsScreenSaverProcess != null) _windowsScreenSaverProcess.Dispose();
                    _windowsScreenSaverProcess = candidate; candidate = null;
                    found = window; return false;
                }
            }
            catch { }
            finally { if (candidate != null) candidate.Dispose(); }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private void OpenWindowsScreenSaverSettings(IWin32Window owner)
    {
        try
        {
            IntPtr existing = FindWindowsScreenSaverDialog();
            if (existing != IntPtr.Zero) { ShowWindow(existing, SW_RESTORE); SetForegroundWindow(existing); return; }
            if (_windowsScreenSaverProcess != null) { _windowsScreenSaverProcess.Dispose(); _windowsScreenSaverProcess = null; }
            _nativeScreenSaverRefresh = null;
            _windowsScreenSaverProcess = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                Arguments = "shell32.dll,Control_RunDLL desk.cpl,,1", UseShellExecute = true
            });
        }
        catch (Exception ex) { MessageBox.Show(owner, L("Could not open Windows Screen Saver Settings: ", "No se pudieron abrir los ajustes de Windows: ") + ex.Message); }
    }

    private void QueueNativeScreenSaverRefresh(ScreenSaverConfig config)
    {
        bool running = false;
        try { running = _windowsScreenSaverProcess != null && !_windowsScreenSaverProcess.HasExited; } catch { }
        if (!running && FindWindowsScreenSaverDialog() == IntPtr.Zero) return;
        _nativeScreenSaverRefresh = config.Copy(); _nativeScreenSaverRefreshUntil = DateTime.UtcNow.AddSeconds(5);
    }

    private static bool TimedScreenSaverMessage(IntPtr window, uint message, uint parameter, IntPtr data, out uint result)
    {
        UIntPtr nativeResult;
        bool ok = SendMessageTimeout(window, message, new UIntPtr(parameter), data, SMTO_ABORTIFHUNG, 100, out nativeResult) != IntPtr.Zero;
        result = unchecked((uint)nativeResult.ToUInt64()); return ok;
    }

    private static string NativeScreenSaverText(IntPtr window, int index)
    {
        IntPtr buffer = Marshal.AllocHGlobal(2048);
        try
        {
            Marshal.WriteInt16(buffer, 0); uint result;
            // The standard control messages below WM_USER are marshalled across processes.
            if (index >= 0)
            {
                if (!TimedScreenSaverMessage(window, 0x0149, (uint)index, IntPtr.Zero, out result) || result > 1000) return null;
                if (!TimedScreenSaverMessage(window, 0x0148, (uint)index, buffer, out result)) return null;
            }
            else if (!TimedScreenSaverMessage(window, 0x000D, 1024, buffer, out result)) return null;
            return Marshal.PtrToStringUni(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void RefreshNativeScreenSaverDialog()
    {
        ScreenSaverConfig choice = _nativeScreenSaverRefresh;
        if (choice == null) return;
        if (DateTime.UtcNow > _nativeScreenSaverRefreshUntil) { _nativeScreenSaverRefresh = null; return; }
        IntPtr dialog = FindWindowsScreenSaverDialog();
        if (dialog == IntPtr.Zero) return;
        if (RefreshScreenSaverPageControls(dialog, choice)) _nativeScreenSaverRefresh = null;
    }

    private static bool RefreshScreenSaverPageControls(IntPtr dialog, ScreenSaverConfig choice)
    {
        IntPtr combo, edit;
        if (!FindScreenSaverPageControls(dialog, out combo, out edit)) return false;
        uint count, selected;
        if (!TimedScreenSaverMessage(combo, 0x0146, 0, IntPtr.Zero, out count) || count < 1 || count > 100) return false;
        int index = 0;
        if (choice.Enabled)
        {
            string name = ScreenSaverDisplayName(choice.Path);
            index = -1;
            for (int i = 1; i < count; i++)
                if (string.Equals(NativeScreenSaverText(combo, i), name, StringComparison.CurrentCultureIgnoreCase))
                { if (index >= 0) return false; index = i; }
            if (index < 0) return false;
        }
        if (!TimedScreenSaverMessage(combo, 0x0147, 0, IntPtr.Zero, out selected)) return false;
        if (selected != (uint)index)
        {
            uint result;
            if (!TimedScreenSaverMessage(combo, 0x014E, (uint)index, IntPtr.Zero, out result) || result != (uint)index) return false;
            if (!TimedScreenSaverMessage(GetParent(combo), 0x0111, unchecked((uint)(GetDlgCtrlID(combo) | (1 << 16))), combo, out result)) return false;
        }
        string minutes = Math.Max(1, choice.Seconds / 60).ToString(CultureInfo.InvariantCulture);
        if (NativeScreenSaverText(edit, -1) != minutes)
        {
            IntPtr text = Marshal.StringToHGlobalUni(minutes);
            try { uint result; if (!TimedScreenSaverMessage(edit, 0x000C, 0, text, out result) || result == 0) return false; }
            finally { Marshal.FreeHGlobal(text); }
        }
        return true;
    }

    private static bool FindScreenSaverPageControls(IntPtr dialog, out IntPtr combo, out IntPtr edit)
    {
        var combos = new List<IntPtr>(); var edits = new List<IntPtr>();
        EnumChildWindows(dialog, delegate(IntPtr window, IntPtr unused)
        {
            if (!IsWindowVisible(window)) return true;
            var name = new StringBuilder(128); GetClassName(window, name, name.Capacity);
            if (name.ToString() == "ComboBox") combos.Add(window);
            else if (name.ToString() == "Edit") edits.Add(window);
            return true;
        }, IntPtr.Zero);
        // Only touch the expected standard screen-saver page, never unrelated dialogs.
        combo = edit = IntPtr.Zero;
        if (combos.Count != 1 || edits.Count != 1) return false;
        combo = combos[0]; edit = edits[0];
        return true;
    }


    // ---------- Backward-compatible config extensions ----------
    private static string EncodeScreenSaver(ScreenSaverConfig c)
    {
        return (c.Enabled ? "1" : "0") + "|" + c.Seconds.ToString(CultureInfo.InvariantCulture) + "|" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(c.Path ?? ""));
    }
    private static ScreenSaverConfig DecodeScreenSaver(string text)
    {
        try
        {
            string[] values = text.Split('|'); int seconds;
            if (values.Length != 3 || !int.TryParse(values[1], out seconds) || seconds < 60 || seconds > 599940) return null;
            return new ScreenSaverConfig { Enabled = values[0] == "1", Seconds = seconds, Path = Encoding.UTF8.GetString(Convert.FromBase64String(values[2])) };
        }
        catch { return null; }
    }

    private bool LoadFeatureConfig(string key, string value)
    {
        if (key == "TVSLOT") { if (value.Length == 1 && value[0] >= 'G' && value[0] <= 'Z') _tvSlot = value[0]; }
        else if (key == "TVPROJECTION") { int n; if (int.TryParse(value, out n) && n >= 0 && n <= 3) _tvProjection = (TvProjection)n; }
        else if (key == "HOLDLEFT" || key == "HOLDRIGHT")
        {
            string[] fields = value.Split('|'); int ms;
            if (fields.Length == 2 && int.TryParse(fields[0], out ms) && ms >= 500 && ms <= 10000)
            {
                char slot = fields[1].Length == 1 && fields[1][0] >= 'A' && fields[1][0] <= 'Z' ? fields[1][0] : '\0';
                if (key == "HOLDLEFT") { _leftHoldMilliseconds = ms; _leftHoldSlot = slot; }
                else { _rightHoldMilliseconds = ms; _rightHoldSlot = slot; }
            }
        }
        else if (key == "SCREENSAVERBASE") _screenSaverFallback = DecodeScreenSaver(value);
        else if (key == "SCREENSAVERALL") _screenSaverAll = DecodeScreenSaver(value);
        else if (key == "SCREENSAVERPLAN")
        {
            int split = value.IndexOf('|'); Guid guid;
            if (split > 0 && Guid.TryParse(value.Substring(0, split), out guid))
            {
                ScreenSaverConfig config = DecodeScreenSaver(value.Substring(split + 1));
                if (config != null) _planScreenSavers[guid.ToString()] = config;
            }
        }
        else return false;
        return true;
    }

    private void SaveFeatureConfig(List<string> lines)
    {
        if (_tvSlot != '\0') lines.Add("TVSLOT=" + _tvSlot);
        lines.Add("TVPROJECTION=" + (int)_tvProjection);
        lines.Add("HOLDLEFT=" + _leftHoldMilliseconds + "|" + (_leftHoldSlot == '\0' ? "" : _leftHoldSlot.ToString()));
        lines.Add("HOLDRIGHT=" + _rightHoldMilliseconds + "|" + (_rightHoldSlot == '\0' ? "" : _rightHoldSlot.ToString()));
        if (_screenSaverFallback != null) lines.Add("SCREENSAVERBASE=" + EncodeScreenSaver(_screenSaverFallback));
        if (_screenSaverAll != null) lines.Add("SCREENSAVERALL=" + EncodeScreenSaver(_screenSaverAll));
        foreach (var kv in _planScreenSavers) lines.Add("SCREENSAVERPLAN=" + kv.Key + "|" + EncodeScreenSaver(kv.Value));
    }

    private void DisposeFeatureResources()
    {
        if (!Environment.HasShutdownStarted && !_blockLaunch) CheckScreenSaverDisplayOffWake();
        if (_featureTimer != null) { _featureTimer.Stop(); _featureTimer.Dispose(); }
        if (_screenSaverSyncTimer != null) { _screenSaverSyncTimer.Stop(); _screenSaverSyncTimer.Dispose(); }
        if (_windowsScreenSaverProcess != null) { _windowsScreenSaverProcess.Dispose(); _windowsScreenSaverProcess = null; }
        _screenSaverDialogChanged = null;
        if (_holdTimer != null) { _holdTimer.Stop(); _holdTimer.Dispose(); }
        if (!Environment.HasShutdownStarted && !_blockLaunch) RestorePreviousDisplay();
        ReleaseTemporaryAwakeRequest();
        EndTemporaryScreenSaverSession();
        if (_trayMenu != null) _trayMenu.Dispose();
        if (_trayMenuHost != null) _trayMenuHost.DestroyHandle();
    }

    private static void WriteAllLinesAtomic(string path, string[] lines)
    {
        string temp = path + ".tmp";
        File.WriteAllLines(temp, lines, Encoding.UTF8);
        if (File.Exists(path)) File.Replace(temp, path, null);
        else File.Move(temp, path);
    }
}
