using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

static partial class Program
{
    private const string StartupRunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string LegacyStartupName = "SwitchPowerTray";
    private const int TaskUpdateWithoutRegistrationTriggers = 4 | 32;
    private const int TaskLogonInteractiveToken = 3;

    internal sealed class StartupState
    {
        public bool HasTask, TaskEnabled, TaskDemandCapable, OwnTask, TaskRunsAtLogon, LegacyPresent, LegacyEnabled, LegacyForeign;
        public bool Actual { get { return (OwnTask && TaskEnabled && TaskRunsAtLogon) || LegacyEnabled; } }
    }

    private static object ComGet(object obj, string property, params object[] args)
    {
        return obj.GetType().InvokeMember(property, BindingFlags.GetProperty, null, obj, args);
    }

    private static object ComCall(object obj, string method, params object[] args)
    {
        return obj.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, obj, args);
    }

    private static bool CmdFlag(string text, string flag)
    {
        return string.Equals((text ?? "").Trim(), flag, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchingPath(string one, string other)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(one) || string.IsNullOrWhiteSpace(other)) return false;
            return string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(one.Trim().Trim('"'))),
                Path.GetFullPath(Environment.ExpandEnvironmentVariables(other.Trim().Trim('"'))), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TrueXml(XmlNode node, bool defaultValue)
    {
        bool value;
        return node != null && bool.TryParse(node.InnerText.Trim(), out value) ? value : defaultValue;
    }

    private static bool OwnAccount(string user, SecurityIdentifier sid)
    {
        if (string.IsNullOrWhiteSpace(user) || sid == null) return false;
        try { return sid.Equals(new SecurityIdentifier(user.Trim())); }
        catch (ArgumentException) { }
        try { return sid.Equals(new NTAccount(user.Trim()).Translate(typeof(SecurityIdentifier))); }
        catch (IdentityNotMappedException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static XmlNamespaceManager StartupNamespace(XmlDocument doc)
    {
        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
        return ns;
    }

    private static XmlDocument StartupXml(string xml)
    {
        var doc = new XmlDocument { XmlResolver = null };
        doc.LoadXml(xml);
        return doc;
    }

    private static StartupState ReadTaskPolicy(XmlDocument doc, string exe, SecurityIdentifier sid)
    {
        var state = new StartupState { HasTask = true };
        XmlNamespaceManager n = StartupNamespace(doc);
        XmlNodeList actions = doc.SelectNodes("/t:Task/t:Actions/*", n);
        XmlNode command = doc.SelectSingleNode("/t:Task/t:Actions/t:Exec/t:Command", n);
        XmlNode arguments = doc.SelectSingleNode("/t:Task/t:Actions/t:Exec/t:Arguments", n);
        XmlNode user = doc.SelectSingleNode("/t:Task/t:Principals/t:Principal/t:UserId", n);
        if (actions.Count != 1 || command == null || arguments == null || user == null ||
            !MatchingPath(command.InnerText, exe) || !CmdFlag(arguments.InnerText, "/elevated-tray") ||
            !OwnAccount(user.InnerText, sid)) return state;

        state.OwnTask = true;
        state.TaskEnabled = TrueXml(doc.SelectSingleNode("/t:Task/t:Settings/t:Enabled", n), true);
        bool startOnBattery = !TrueXml(doc.SelectSingleNode("/t:Task/t:Settings/t:DisallowStartIfOnBatteries", n), false);
        bool stopOnBattery = TrueXml(doc.SelectSingleNode("/t:Task/t:Settings/t:StopIfGoingOnBatteries", n), false);
        state.TaskDemandCapable = TrueXml(doc.SelectSingleNode("/t:Task/t:Settings/t:AllowStartOnDemand", n), true)
            && startOnBattery && !stopOnBattery;
        foreach (XmlNode trigger in doc.SelectNodes("/t:Task/t:Triggers/t:LogonTrigger", n))
        {
            XmlNode triggerUser = trigger.SelectSingleNode("t:UserId", n);
            if (TrueXml(trigger.SelectSingleNode("t:Enabled", n), true) &&
                (triggerUser == null || string.IsNullOrWhiteSpace(triggerUser.InnerText) || OwnAccount(triggerUser.InnerText, sid)))
                state.TaskRunsAtLogon = true;
        }
        return state;
    }

    private static bool ReadLegacyApproval()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, false))
        {
            byte[] approval = key == null ? null : key.GetValue(LegacyStartupName) as byte[];
            // Absent means the user has not disabled the original Run registration.
            return approval == null || approval.Length == 0 || (approval[0] != 3 && approval[0] != 7);
        }
    }

    private static void ReadLegacyStartup(StartupState state, string exe)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRunKey, false))
        {
            object value = key == null ? null : key.GetValue(LegacyStartupName);
            state.LegacyPresent = value != null;
            state.LegacyForeign = state.LegacyPresent && !MatchingPath(value as string, exe);
            state.LegacyEnabled = state.LegacyPresent && !state.LegacyForeign && ReadLegacyApproval();
        }
    }

    private static bool MissingStartupTask(Exception ex)
    {
        while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
        return ex.HResult == unchecked((int)0x80070002) || ex.HResult == unchecked((int)0x8004130F);
    }

    private static void ReleaseStartupCom(object obj)
    {
        if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
    }

    private static T WithStartupTask<T>(Func<object, object, T> use)
    {
        object service = null, folder = null, task = null;
        try
        {
            Type type = Type.GetTypeFromProgID("Schedule.Service", true);
            service = Activator.CreateInstance(type);
            ComCall(service, "Connect", Type.Missing, Type.Missing, Type.Missing, Type.Missing);
            folder = ComCall(service, "GetFolder", "\\");
            try { task = ComCall(folder, "GetTask", ElevatedTaskName); }
            catch (Exception ex) { if (!MissingStartupTask(ex)) throw; }
            return use(folder, task);
        }
        finally
        {
            ReleaseStartupCom(task);
            ReleaseStartupCom(folder);
            ReleaseStartupCom(service);
        }
    }

    internal static StartupState CurrentStartup()
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
        {
            StartupState state = WithStartupTask((folder, task) => task == null
                ? new StartupState()
                : ReadTaskPolicy(StartupXml((string)ComGet(task, "Xml")), Application.ExecutablePath, id.User));
            ReadLegacyStartup(state, Application.ExecutablePath);
            return state;
        }
    }

    private static bool CanStartInstalledTask()
    {
        try
        {
            StartupState s = CurrentStartup();
            return s.OwnTask && s.TaskEnabled && s.TaskDemandCapable;
        }
        catch { return false; }
    }

    private static void RemoveOwnLegacyStartup()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRunKey, true))
        {
            if (key != null && MatchingPath(key.GetValue(LegacyStartupName) as string, Application.ExecutablePath))
                key.DeleteValue(LegacyStartupName, false);
        }
    }

    private static void SetTaskLogon(XmlDocument doc, bool enabled, string user)
    {
        XmlNamespaceManager n = StartupNamespace(doc);
        XmlNodeList triggerNodes = doc.SelectNodes("/t:Task/t:Triggers/*", n);
        if (triggerNodes.Count != 1 || triggerNodes[0].LocalName != "LogonTrigger")
            throw new InvalidOperationException("Unexpected triggers in the SwitchPowerTray task.");
        XmlNode trigger = triggerNodes[0];
        XmlNode triggerUser = trigger.SelectSingleNode("t:UserId", n);
        if (triggerUser == null)
        {
            triggerUser = doc.CreateElement("UserId", n.LookupNamespace("t"));
            XmlNode delay = trigger.SelectSingleNode("t:Delay", n);
            if (delay == null) trigger.AppendChild(triggerUser); else trigger.InsertBefore(triggerUser, delay);
        }
        triggerUser.InnerText = user;
        XmlNode enabledNode = trigger.SelectSingleNode("t:Enabled", n);
        if (enabledNode == null)
        {
            enabledNode = doc.CreateElement("Enabled", n.LookupNamespace("t"));
            trigger.InsertBefore(enabledNode, triggerUser);
        }
        enabledNode.InnerText = enabled ? "true" : "false";
        XmlNode setting = doc.SelectSingleNode("/t:Task/t:Settings/t:Enabled", n);
        if (setting != null) setting.InnerText = "true";
    }

    private static void PutTaskLogon(bool enabled)
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
        {
            WithStartupTask((folder, task) =>
            {
                if (task == null) throw new InvalidOperationException("The SwitchPowerTray task was not found.");
                XmlDocument doc = StartupXml((string)ComGet(task, "Xml"));
                StartupState state = ReadTaskPolicy(doc, Application.ExecutablePath, id.User);
                if (!state.OwnTask) throw new InvalidOperationException("The existing task belongs to a different program or user.");
                SetTaskLogon(doc, enabled, id.User.Value);
                object changed = null;
                try
                {
                    changed = ComCall(folder, "RegisterTask", ElevatedTaskName, doc.OuterXml,
                        TaskUpdateWithoutRegistrationTriggers, id.User.Value, null, TaskLogonInteractiveToken, null);
                }
                finally { ReleaseStartupCom(changed); }
                return true;
            });
        }
    }

    internal static bool SetStartupElevated(bool enable)
    {
        if (!IsRunningElevated()) return false;
        StartupState before = CurrentStartup();
        if ((before.HasTask && (!before.OwnTask || (enable && !before.TaskDemandCapable))) || before.LegacyForeign) return false;
        if (!before.HasTask)
        {
            if (enable && !InstallElevatedTask(true)) return false;
        }
        else if (before.TaskRunsAtLogon != enable || (enable && !before.TaskEnabled))
        {
            PutTaskLogon(enable);
        }
        StartupState taskNow = CurrentStartup();
        bool effectiveTask = taskNow.OwnTask && taskNow.TaskEnabled && taskNow.TaskRunsAtLogon;
        if (effectiveTask != enable || (enable && !taskNow.TaskDemandCapable)) return false;
        if (taskNow.LegacyPresent) RemoveOwnLegacyStartup();
        StartupState final = CurrentStartup();
        return final.Actual == enable && !final.LegacyPresent;
    }

    private static void MigrateDuplicateStartupOnce()
    {
        if (!IsRunningElevated()) return;
        try
        {
            StartupState state = CurrentStartup();
            if (state.OwnTask && state.TaskEnabled && state.TaskDemandCapable && state.LegacyPresent && !state.LegacyForeign)
                SetStartupElevated(state.Actual);
        }
        catch (Exception) { /* Leave the original registration intact so the menu can report it. */ }
    }

    private static bool SameRequestingSid(string expected)
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent()) return id.User != null &&
            string.Equals(id.User.Value, expected, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool RequestStartupOperation(string arguments)
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
        {
            using (Process p = Process.Start(new ProcessStartInfo {
                FileName = Application.ExecutablePath, Arguments = arguments + " " + id.User.Value,
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Application.StartupPath }))
            {
                return p != null && p.WaitForExit(25000) && p.ExitCode == 0;
            }
        }
    }

    private static bool RegisterNewStartupTask(string xml)
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
        {
            return WithStartupTask((folder, task) =>
            {
                if (task != null) return false;
                object created = null;
                try
                {
                    created = ComCall(folder, "RegisterTask", ElevatedTaskName, xml, 2 | 32,
                        id.User.Value, null, TaskLogonInteractiveToken, null);
                    return created != null;
                }
                finally { ReleaseStartupCom(created); }
            });
        }
    }

    private static bool InstallDemandLauncher()
    {
        if (!IsRunningElevated()) return false;
        StartupState state = CurrentStartup();
        if (state.HasTask) return state.OwnTask && state.TaskEnabled && state.TaskDemandCapable;
        if (state.LegacyForeign) return false;
        if (!InstallElevatedTask(state.LegacyEnabled)) return false;
        MigrateDuplicateStartupOnce();
        return true;
    }

    internal static void TestStartupPolicy(Action<string, bool> check)
    {
        const string path = @"C:\Program Files\Switch Power Plan.exe";
        const string sidText = "S-1-5-21-1-2-3-1001";
        var sid = new SecurityIdentifier(sidText);
        string xml = "<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
            "<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>" +
            "<Principals><Principal><UserId>" + sidText + "</UserId></Principal></Principals>" +
            "<Settings><Enabled>true</Enabled><AllowStartOnDemand>true</AllowStartOnDemand></Settings>" +
            "<Actions><Exec><Command>" + path + "</Command><Arguments>/elevated-tray</Arguments></Exec></Actions></Task>";
        var doc = StartupXml(xml);
        StartupState state = ReadTaskPolicy(doc, path, sid);
        check("Startup detects the actual owned logon task", state.OwnTask && state.Actual && state.TaskDemandCapable);
        SetTaskLogon(doc, false, sidText);
        state = ReadTaskPolicy(doc, path, sid);
        check("Disabling startup leaves an enabled on-demand launcher", state.OwnTask && !state.Actual && state.TaskEnabled && state.TaskDemandCapable);
        state.LegacyEnabled = true;
        check("Legacy-only startup remains visible during migration", state.Actual);
        SetTaskLogon(doc, true, sidText);
        check("Enabling startup restores owned logon trigger", ReadTaskPolicy(doc, path, sid).Actual);
        check("Different executable is not treated as our task", !ReadTaskPolicy(doc, @"C:\Other\Switch Power Plan.exe", sid).OwnTask);
        check("Different Windows user is not treated as our task", !ReadTaskPolicy(doc, path, new SecurityIdentifier("S-1-5-21-1-2-3-1002")).OwnTask);
    }
}

public sealed partial class TrayContext
{
    private ToolStripMenuItem BuildStartupMenuItem()
    {
        var item = new ToolStripMenuItem(L("Start with Windows", "Iniciar con Windows"));
        Action refresh = delegate
        {
            try
            {
                Program.StartupState state = Program.CurrentStartup();
                item.Checked = state.Actual;
                item.Enabled = (!state.HasTask || state.OwnTask) && !state.LegacyForeign;
                item.ToolTipText = item.Enabled
                    ? L("Manual launching remains available when off.", "Puedes abrir la app manualmente aunque est\u00e9 desactivado.")
                    : L("A startup registration belongs to a different location or Windows user.", "Hay un inicio registrado para otra ubicaci\u00f3n o usuario de Windows.");
            }
            catch
            {
                item.Checked = false; item.Enabled = false;
                item.Text = L("Start with Windows (unavailable)", "Iniciar con Windows (no disponible)");
            }
        };
        item.Click += delegate
        {
            bool desired = !item.Checked;
            CloseContextMenu();
            bool ok = false;
            try
            {
                ok = Program.IsRunningElevated() ? Program.SetStartupElevated(desired)
                    : Program.RequestStartupOperation("/set-startup " + (desired ? "on" : "off"));
            }
            catch { /* Verify and report below. */ }
            if (!ok)
                MessageBox.Show(L("Windows could not confirm the startup change. Reopen Settings to see the current state.",
                    "Windows no pudo confirmar el cambio de inicio. Vuelve a abrir Configuraci\u00f3n para ver el estado actual."),
                    L("Switch Power Plan", "Cambiar plan de energ\u00eda"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        refresh();
        return item;
    }
}
