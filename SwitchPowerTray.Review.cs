using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

public sealed partial class TrayContext
{
    private static void DisposeMenuItems(ToolStripMenuItem owner)
    {
        ToolStripItemCollection items = owner.DropDownItems;
        while (items.Count > 0)
        {
            ToolStripItem item = items[items.Count - 1];
            items.RemoveAt(items.Count - 1);
            item.Dispose();
        }
    }

    private bool IsListedPlan(string guid)
    {
        return !string.IsNullOrEmpty(guid) && plans.Exists(p =>
            string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseTimeoutMinutes(string text, out uint seconds)
    {
        seconds = 0;
        uint minutes;
        if (!uint.TryParse((text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
            || minutes > (uint.MaxValue - 1) / 60)
            return false;
        seconds = minutes * 60;
        return true;
    }

    private void AddUnavailableSetting(ToolStripMenuItem parent)
    {
        parent.DropDownItems.Add(new ToolStripMenuItem(L("Windows could not read this setting.",
            "Windows no pudo leer esta opci\u00f3n.")) { Enabled = false });
    }

    private void ShowChangeError(string message)
    {
        if (tray != null)
            tray.ShowBalloonTip(5000, L("Switch Power Plan", "Cambiar plan de energ\u00eda"), message, ToolTipIcon.Warning);
    }

    private bool TryWritePowerSetting(Guid scheme, Guid subgroup, Guid setting, bool ac, uint value)
    {
        try
        {
            uint rc = ac ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, value)
                         : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, value);
            if (rc != 0) return WarnPowerSetting("PowerWrite", rc);
            uint actual;
            rc = ac ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out actual)
                    : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out actual);
            if (rc != 0 || actual != value) return WarnPowerSetting("PowerRead", rc);
            if (string.Equals(GetActiveSchemeGuid(), scheme.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                rc = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                if (rc != 0) return WarnPowerSetting("PowerSetActiveScheme", rc);
            }
            return true;
        }
        catch (Exception ex)
        {
            LogSpecialIntegration("PowerSetting", ex.Message);
            return WarnPowerSetting("Exception", 0);
        }
    }

    private bool WarnPowerSetting(string stage, uint code)
    {
        LogSpecialIntegration("PowerSetting", stage + " could not confirm the setting (" + code + ")");
        ShowChangeError(L("Windows could not confirm the setting. Reopen the menu to see the current value.",
            "Windows no pudo confirmar el ajuste. Vuelve a abrir el men\u00fa para ver el valor actual."));
        return false;
    }

    internal static int RunReviewSelfTest()
    {
        var log = new List<string>();
        int passed = 0, failed = 0;
        Action<string, bool> check = (name, good) =>
        {
            log.Add((good ? "PASS " : "FAIL ") + name);
            if (good) passed++; else failed++;
        };
        try
        {
            var ctx = new TrayContext(false, true);
            string start = GetActiveSchemeGuid();
            check("Native enumeration returned schemes", ctx.plans.Count > 0);
            check("Active scheme is listed", ctx.IsListedPlan(start));
            check("No duplicate scheme IDs", new HashSet<string>(ctx.plans.ConvertAll(p => p.Guid)).Count == ctx.plans.Count);
            check("Active scheme has its readable name", ctx.FindPlanName(start) != start);
            check("An invalid GUID will not activate", !ctx.TrySetActive("invalid"));
            check("A missing scheme is not offered", !ctx.IsListedPlan(Guid.Empty.ToString()));
            uint seconds;
            check("Never is accepted", TryParseTimeoutMinutes("0", out seconds) && seconds == 0);
            check("60 minutes become 3600 seconds", TryParseTimeoutMinutes(" 60 ", out seconds) && seconds == 3600);
            check("Negative time rejected", !TryParseTimeoutMinutes("-1", out seconds));
            check("Overflow rejected", !TryParseTimeoutMinutes("4294967295", out seconds));
            check("Maximum representable minutes accepted", TryParseTimeoutMinutes("71582788", out seconds));
            check("Just above maximum rejected", !TryParseTimeoutMinutes("71582789", out seconds));
            using (var holder = new ToolStripMenuItem("Disposable items"))
            {
                var child = new ToolStripMenuItem("Temporary child");
                bool disposedChild = false;
                child.Disposed += (sender, args) => disposedChild = true;
                holder.DropDownItems.Add(child);
                DisposeMenuItems(holder);
                check("Menu children disposed and collection empty", disposedChild && holder.DropDownItems.Count == 0);
            }
            MethodInfo opening = typeof(ToolStripDropDownItem).GetMethod("OnDropDownShow",
                BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(EventArgs) }, null);
            if (opening == null) throw new InvalidOperationException("WinForms menu opening was not available");
            Action<ToolStripMenuItem> open = item => opening.Invoke(item, new object[] { EventArgs.Empty });
            foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Spanish })
            {
                ctx.uiLanguage = language;
                ctx.VerifyWizardLayout(language.ToString(), check);
                ctx.VerifyPlanEditor(language.ToString(), check);
                ctx.VerifyPowerSettingsWindow(language.ToString(), check);
                using (var menu = ctx.BuildMenu())
                {
                    string lang = language.ToString();
                    check(lang + " top-level order: status, settings, switch, awake, separator, exit", menu.Items.Count == 6 && menu.Items[0].Name == "CurrentPlan" && (menu.Items[1].Text == "Settings" || menu.Items[1].Text == "Configuraci\u00f3n") && (menu.Items[2].Text == "Switch to\u2026" || menu.Items[2].Text == "Cambiar a\u2026") && (menu.Items[3].Text == "Keep awake temporarily" || menu.Items[3].Text == "Mantener despierto temporalmente") && menu.Items[4] is ToolStripSeparator && (menu.Items[5].Text == "Exit" || menu.Items[5].Text == "Salir"));
                    var sw = (ToolStripMenuItem)menu.Items[2];
                    var settings = (ToolStripMenuItem)menu.Items[1];
                    var temporary = (ToolStripMenuItem)menu.Items[3];
                    open(sw);
                    check(lang + " switch options", sw.DropDownItems.Count > 0);
                    check(lang + " Quick and Advanced available", temporary.DropDownItems[0].Enabled && temporary.DropDownItems[1].Enabled);
                    open(settings);
                    check(lang + " advanced submenu populated", settings.DropDownItems.Count == 4);
                    check(lang + " Windows power settings opens one window", settings.DropDownItems[1].Name == "PowerSettingsWindow" && !((ToolStripMenuItem)settings.DropDownItems[1]).HasDropDownItems);
                    ToolStripItem old = settings.DropDownItems[0];
                    bool disposed = false;
                    old.Disposed += (sender, args) => disposed = true;
                    open(settings);
                    check(lang + " previous menu items disposed after reopening", disposed && !ReferenceEquals(old, settings.DropDownItems[0]));
                    foreach (ToolStripItem node in settings.DropDownItems)
                    {
                        var branch = node as ToolStripMenuItem;
                        if (branch == null) continue;
                        int leaves = 0;
                        int nested = 0;
                        Action<ToolStripMenuItem, int> inspect = null;
                        inspect = (item, depth) =>
                        {
                            if (depth > 7) throw new InvalidOperationException("Unexpectedly deep dropdown");
                            open(item);
                            if (!item.HasDropDownItems) { leaves++; return; }
                            nested++;
                            if (item.Text.Contains("Customize") || item.Text.Contains("Personalizar"))
                                check(lang + " power submenu: " + item.Text, item.DropDownItems.Count == ctx.plans.Count);
                            foreach (ToolStripItem child in item.DropDownItems)
                            {
                                var next = child as ToolStripMenuItem;
                                if (next != null) inspect(next, depth + 1);
                            }
                        };
                        inspect(branch, 0);
                        if (branch.HasDropDownItems)
                        {
                            log.Add("MENU " + lang + " " + branch.Text + ": groups=" + nested + ", options=" + leaves);
                            check(lang + " options under " + branch.Text, leaves > 0);
                            if (branch.Text.Contains("Customize") || branch.Text.Contains("Personalizar"))
                                check(lang + " device and AC/DC choices under " + branch.Text, nested >= 4 && leaves > 10);
                        }
                    }
                }
            }
            DateTime t = new DateTime(2026,12,10,0,0,0,DateTimeKind.Utc);
            check("Idle before first sample keeps awake", ctx.UpdateTransferPhase(true,0,t) && ctx._transferPhase == TransferPhase.Waiting);
            check("Real activity is recognized", ctx.UpdateTransferPhase(true,1024*1024,t) && ctx._transferPhase == TransferPhase.Active);
            check("Short pause does not end the session", ctx.UpdateTransferPhase(true,0,t.AddSeconds(1)) && ctx._transferPhase == TransferPhase.Quiet);
            check("A missing counter sample cannot end the session", ctx.UpdateTransferPhase(false,0,t.AddSeconds(30)) && ctx._transferPhase == TransferPhase.NoReading);
            check("After a failed sample, a brief zero reading is not enough", ctx.UpdateTransferPhase(true,0,t.AddSeconds(31)));
            check("Confirmed inactivity ends after grace", !ctx.UpdateTransferPhase(true,0,t.AddMinutes(1)));
            ctx.VerifySessionSafeguards(check);
            ctx.VerifyShortcuts(check);
            ctx.TestScreenReleaseChanges(check);
            Program.TestStartupPolicy(check);
            ctx.VerifyIconVariants(check);
            check("Active scheme unchanged by tests", string.Equals(start, GetActiveSchemeGuid(), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) { failed++; log.Add(ex.ToString()); }
        log.Add("Passed=" + passed + " Failed=" + failed);
        File.WriteAllLines(Path.Combine(Application.StartupPath, "Self-test.txt"), log.ToArray());
        return failed == 0 ? 0 : 1;
    }
}