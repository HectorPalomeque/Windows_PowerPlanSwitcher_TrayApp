using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

public sealed partial class TrayContext
{
    private static readonly TimeSpan TransferWaitingLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TransferNoReadingLimit = TimeSpan.FromMinutes(2);
    private TimeSpan? _transferUnreadableSince;
    private bool _transferExpired;

    private static bool TransferDeadlineExpired(bool readable, bool seenActivity, TimeSpan elapsed, ref TimeSpan? unreadableSince)
    {
        if (!seenActivity && elapsed >= TransferWaitingLimit) return true;
        if (unreadableSince.HasValue && elapsed - unreadableSince.Value >= TransferNoReadingLimit) return true;
        if (readable) unreadableSince = null;
        else if (!unreadableSince.HasValue) unreadableSince = elapsed;
        return false;
    }

    private ComboBox CreateTemporarySaverChoice(string name)
    {
        var picker = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 390,
            AccessibleName = L("Screen saver during the session", "Protector de pantalla durante la sesi\u00f3n") };
        picker.Items.AddRange(new object[] { L("Keep current screen saver setting", "Conservar el ajuste del protector"),
            L("Enable screen saver during the session", "Activar el protector durante la sesi\u00f3n"),
            L("Disable screen saver during the session", "Desactivar el protector durante la sesi\u00f3n") });
        picker.SelectedIndex = 0;
        return picker;
    }

    private static bool? ReadTemporarySaverChoice(ComboBox picker)
    {
        if (picker.SelectedIndex == 1) return true;
        if (picker.SelectedIndex == 2) return false;
        return null;
    }

    private void VerifySessionSafeguards(Action<string, bool> check)
    {
        TimeSpan? missing = null;
        check("A transfer cannot wait indefinitely for initial activity",
              !TransferDeadlineExpired(true, false, TransferWaitingLimit - TimeSpan.FromMilliseconds(1), ref missing) &&
              TransferDeadlineExpired(true, false, TransferWaitingLimit, ref missing));
        missing = null;
        var activeTime = TimeSpan.FromMinutes(10);
        check("Expired unreadable interval cancels monitoring even if the next reading returns",
              !TransferDeadlineExpired(false, true, activeTime, ref missing) &&
              !TransferDeadlineExpired(false, true, activeTime + TransferNoReadingLimit - TimeSpan.FromMilliseconds(1), ref missing) &&
              TransferDeadlineExpired(true, true, activeTime + TransferNoReadingLimit, ref missing));
        missing = null;
        TransferDeadlineExpired(false, true, activeTime, ref missing);
        check("A timely reading clears the unreadable timer",
              !TransferDeadlineExpired(true, true, activeTime + TimeSpan.FromSeconds(10), ref missing) && !missing.HasValue);
        using (var choice = CreateTemporarySaverChoice("Verifier"))
        using (var start = new CheckBox())
        using (var display = new CheckBox())
        using (var immediately = new RadioButton { Checked = true })
        {
            WireTemporaryStartOptions(choice, start, display, immediately);
            check("Screen saver defaults to preserve without starting it", !ReadTemporarySaverChoice(choice).HasValue && !start.Enabled);
            choice.SelectedIndex = 1;
            start.Checked = true;
            check("Screen saver enable allows immediate start", ReadTemporarySaverChoice(choice) == true && start.Enabled && start.Checked);
            display.Checked = true;
            check("Immediate display off and immediate saver cannot coexist", !start.Checked);
            choice.SelectedIndex = 2;
            check("Explicit disable is different from preserve", ReadTemporarySaverChoice(choice) == false && !start.Enabled);
        }
    }

    private static void PlaceTemporaryControl(Control control, Control parent, int x, int y, int width, int height)
    {
        parent.Controls.Add(control);
        control.SetBounds(x, y, width, height);
        control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
    }

    private Action SetupTemporaryWizard(Form f, Label intro, Panel triggerModes,
        RadioButton window, RadioButton process, RadioButton activity,
        ComboBox windowTarget, ComboBox processTarget, ComboBox activityTarget, Button refresh,
        Button captureProcess, Button captureActivity, Label captureStatus,
        Label processRuleLabel, ComboBox processRule, Label activityRuleLabel, ComboBox activityRule,
        Label activityTargetLabel, CheckBox activitySource, CheckBox activityDestination, Label dataHelp, Label triggerHelp,
        Label endActionLabel, ComboBox endAction, Label planLabel, ComboBox plan,
        CheckBox displayOff, Panel displayTiming, RadioButton displayAfter, NumericUpDown displayDelay,
        ComboBox saver, CheckBox startSaver, Label saverHelp, Button start, Button cancel)
    {
        f.Text = L("Keep awake until a task finishes", "Mantener despierto hasta que termine una tarea");
        f.Name = "KeepAwakeTaskWizard";
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.ClientSize = new Size(718, 472);
        intro.Text = L("Keep the computer awake without changing its power plan.",
                       "Mant\u00e9n el equipo despierto sin cambiar su plan de energ\u00eda.");
        PlaceTemporaryControl(intro, f, 16, 15, 682, 28);
        var tabs = new TabControl { Name = "TemporaryWizardTabs", Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        tabs.SetBounds(14, 46, 690, 312);
        f.Controls.Add(tabs);
        var triggerPage = new TabPage(L("1. What to watch", "1. Qu\u00e9 vigilar")) { Name = "WatchPage", AutoScroll = true };
        var endPage = new TabPage(L("2. When it ends", "2. Al terminar")) { Name = "EndPage", AutoScroll = true };
        var screenPage = new TabPage(L("3. Screen", "3. Pantalla")) { Name = "ScreenPage", AutoScroll = true };
        tabs.TabPages.AddRange(new[] {triggerPage, endPage, screenPage});

        window.Text = L("Open window", "Ventana abierta");
        process.Text = L("App process", "Proceso de una app");
        activity.Text = L("Transfer or file activity", "Transferencia o actividad");
        window.AutoSize = process.AutoSize = activity.AutoSize = false;
        window.SetBounds(4, 2, 200, 28);
        process.SetBounds(213, 2, 222, 28);
        activity.SetBounds(444, 2, 220, 28);
        PlaceTemporaryControl(triggerModes, triggerPage, 10, 10, 660, 32);
        var pick = new Label { Name = "TemporaryTargetLabel", AutoEllipsis = true };
        PlaceTemporaryControl(pick, triggerPage, 12, 53, 646, 22);
        windowTarget.AccessibleName = L("Window to watch", "Ventana a vigilar");
        processTarget.AccessibleName = L("Process to watch", "Proceso a vigilar");
        refresh.Name = "WizardRefresh"; captureProcess.Name = "WizardCaptureProcess"; captureActivity.Name = "WizardCaptureActivity";
        activityTarget.AccessibleName = L("Activity to watch", "Actividad a vigilar");
        windowTarget.Name = "WizardWindowTarget"; processTarget.Name = "WizardProcessTarget"; activityTarget.Name = "WizardActivityTarget";
        PlaceTemporaryControl(windowTarget, triggerPage, 12, 79, 432, 26);
        PlaceTemporaryControl(processTarget, triggerPage, 12, 79, 432, 26);
        PlaceTemporaryControl(activityTarget, triggerPage, 12, 79, 432, 26);
        activityTarget.DropDownWidth = Math.Max(432, Math.Min(820, Screen.PrimaryScreen.WorkingArea.Width - 40));
        activityTarget.IntegralHeight = false;
        activityTarget.MaxDropDownItems = 12;
        PlaceTemporaryControl(refresh, triggerPage, 452, 77, 86, 28);
        PlaceTemporaryControl(captureProcess, triggerPage, 545, 77, 116, 28);
        PlaceTemporaryControl(captureActivity, triggerPage, 545, 77, 116, 28);
        processRuleLabel.Text = activityRuleLabel.Text = L("Consider the task finished:", "Dar la tarea por terminada:");
        PlaceTemporaryControl(processRuleLabel, triggerPage, 12, 123, 182, 28);
        PlaceTemporaryControl(activityRuleLabel, triggerPage, 12, 123, 182, 28);
        PlaceTemporaryControl(processRule, triggerPage, 198, 122, 463, 27);
        PlaceTemporaryControl(activityRule, triggerPage, 198, 122, 463, 27);
        processRule.DropDownWidth = activityRule.DropDownWidth = 570;
        activityTargetLabel.Hide();
        // The primary label already explains what is being picked; avoid the duplicate.
        activityTargetLabel.Parent = null;
        f.Disposed += delegate { activityTargetLabel.Dispose(); };
        PlaceTemporaryControl(activitySource, triggerPage, 12, 158, 304, 25);
        PlaceTemporaryControl(activityDestination, triggerPage, 323, 158, 338, 25);
        PlaceTemporaryControl(captureStatus, triggerPage, 12, 191, 648, 37);
        PlaceTemporaryControl(dataHelp, triggerPage, 12, 231, 648, 50);
        dataHelp.Text = L("Activity is estimated from app reads and writes, not a specific file or website. Waits up to 5 min for activity or 2 min without readings; a timeout skips the end action.",
                          "Mide lecturas y escrituras de la app, no un archivo o sitio exacto. Espera hasta 5 min por actividad o 2 min sin lecturas; al agotar la espera, omite la acci\u00f3n final.");
        PlaceTemporaryControl(triggerHelp, triggerPage, 12, 233, 648, 45);

        endActionLabel.Text = L("After the task finishes:", "Cuando termine la tarea:");
        endAction.Name = "WizardEndAction";
        endAction.Items[(int)TemporaryEndAction.Nothing] = L("Keep the current plan (no action)", "Mantener el plan actual (sin acci\u00f3n)");
        endAction.Items[(int)TemporaryEndAction.ReturnToSlot] = L("Switch to a different power plan", "Cambiar a un plan de energ\u00eda");
        endAction.Items[(int)TemporaryEndAction.Lock] = L("Lock Windows", "Bloquear Windows");
        endAction.Items[(int)TemporaryEndAction.ShutDown] = L("Shut down the computer", "Apagar el equipo");
        planLabel.Text = L("Power plan to activate:", "Plan de energ\u00eda que se activar\u00e1:");
        PlaceTemporaryControl(endActionLabel, endPage, 14, 20, 600, 24);
        PlaceTemporaryControl(endAction, endPage, 14, 51, 430, 28);
        PlaceTemporaryControl(planLabel, endPage, 14, 97, 600, 24);
        PlaceTemporaryControl(plan, endPage, 14, 129, 430, 28);
        var endHelp = new Label { Name = "WizardEndExplanation" };
        PlaceTemporaryControl(endHelp, endPage, 14, 184, 640, 55);
        endHelp.Text = L("Ending the session releases the keep-awake request. It does not turn the screen back on.",
                         "Al terminar, se libera la solicitud que mantiene despierto al equipo. No se vuelve a encender la pantalla.");

        displayOff.Text = L("Turn off the display during the session", "Apagar la pantalla durante la sesi\u00f3n");
        PlaceTemporaryControl(displayOff, screenPage, 14, 22, 634, 26);
        PlaceTemporaryControl(displayTiming, screenPage, 27, 54, 530, 35);
        PlaceTemporaryControl(saver, screenPage, 14, 114, 574, 26);
        PlaceTemporaryControl(startSaver, screenPage, 32, 148, 628, 26);
        PlaceTemporaryControl(saverHelp, screenPage, 14, 189, 648, 53);
        saverHelp.Text = L("Screen off and the screen saver are separate. You can start the saver now and turn off the display later, but not request both immediately.",
                           "Apagar la pantalla y usar el protector son opciones distintas. Puedes iniciar el protector ahora y apagar la pantalla despu\u00e9s, pero no hacer ambas cosas al instante.");

        var summary = new Label { Name = "TemporaryWizardSummary", BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(7, 5, 7, 4),
            AutoEllipsis = true, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom };
        summary.SetBounds(14, 365, 690, 57); f.Controls.Add(summary);
        var back = new Button { Name = "TemporaryWizardBack", Text = L("Back", "Atr\u00e1s") };
        var next = new Button { Name = "TemporaryWizardNext", Text = L("Next", "Siguiente") };
        PlaceTemporaryControl(back, f, 383, 431, 90, 30);
        PlaceTemporaryControl(next, f, 484, 431, 98, 30);
        PlaceTemporaryControl(start, f, 484, 431, 98, 30);
        PlaceTemporaryControl(cancel, f, 594, 431, 110, 30);
        foreach (Control c in new Control[] { back, next, start, cancel })
            c.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        start.Name = "TemporaryWizardStart";
        back.Click += delegate { if (tabs.SelectedIndex > 0) tabs.SelectedIndex--; };
        next.Click += delegate { if (tabs.SelectedIndex < 2) tabs.SelectedIndex++; };
        Action update = delegate
        {
            ComboBox target = window.Checked ? windowTarget : (process.Checked ? processTarget : activityTarget);
            pick.Text = window.Checked ? L("Choose the window that must stay open:", "Elige la ventana que debe permanecer abierta:")
                : process.Checked ? L("Choose a running process or capture newly started processes:", "Elige un proceso en ejecución o captura los que se inicien después:")
                : L("Choose a detected transfer or file activity:", "Elige una transferencia o actividad detectada:");
            var action = (TemporaryEndAction)endAction.SelectedIndex;
            string end = action == TemporaryEndAction.ReturnToSlot && plan.SelectedItem != null
                ? plan.GetItemText(plan.SelectedItem) : endAction.GetItemText(endAction.SelectedItem);
            string watched = target.SelectedItem == null ? L("Choose what to watch", "Elige qué vigilar") : target.GetItemText(target.SelectedItem);
            watched = watched.Replace("\r", " ").Replace("\n", " ");
            if (watched.Length > 70) watched = watched.Substring(0, 67) + "...";
            string display = displayOff.Checked
                ? (displayAfter.Checked ? L("Off after ", "Apagar en ") + displayDelay.Value + " min" : L("Off immediately", "Apagar al iniciar"))
                : L("Keep display on", "Mantener la pantalla encendida");
            string saverMode = startSaver.Checked ? L("Start saver now", "Iniciar protector al comenzar") : saver.GetItemText(saver.SelectedItem);
            summary.Text = L("Watch: ", "Vigilar: ") + watched + Environment.NewLine +
                L("Then: ", "Al terminar: ") + end + Environment.NewLine +
                L("Screen: ", "Pantalla: ") + display + " | " + saverMode;
            endHelp.Text = action == TemporaryEndAction.Restart || action == TemporaryEndAction.ShutDown
                ? L("Save your work first. You will confirm this action before starting the session.",
                    "Guarda tu trabajo primero. Se te pedirá confirmar esta acción antes de iniciar.")
                : L("Ending the session releases the keep-awake request. It does not turn the screen back on.",
                    "Al terminar, se libera la solicitud que mantiene despierto al equipo. No se vuelve a encender la pantalla.");
            back.Visible = tabs.SelectedIndex > 0;
            next.Visible = tabs.SelectedIndex < 2;
            start.Visible = tabs.SelectedIndex == 2;
            triggerHelp.Top = window.Checked ? 123 : 233;
            endHelp.Top = action == TemporaryEndAction.ReturnToSlot ? 184 : 97;
            displayTiming.Visible = displayOff.Checked;
            startSaver.Visible = ReadTemporarySaverChoice(saver) == true;
            saverHelp.Top = ReadTemporarySaverChoice(saver) == true ? 189 : 151;
            bool ready = target.SelectedItem != null && (action != TemporaryEndAction.ReturnToSlot || plan.SelectedItem != null);
            start.Enabled = ready;
            f.AcceptButton = tabs.SelectedIndex < 2 ? next : (start.Parent == f ? start : null);
        };
        tabs.SelectedIndexChanged += delegate { update(); };
        foreach (ComboBox cb in new[] { windowTarget, processTarget, activityTarget, endAction, plan, saver })
            cb.SelectedIndexChanged += delegate { update(); };
        foreach (CheckBox cb in new[] { displayOff, startSaver })
            cb.CheckedChanged += delegate { update(); };
        displayAfter.CheckedChanged += delegate { update(); };
        displayDelay.ValueChanged += delegate { update(); };
        f.CancelButton = cancel;
        return update;
    }

    private static Control FindWizardControl(Form form, string name)
    {
        Control[] result = form.Controls.Find(name, true);
        if (result.Length != 1) throw new InvalidOperationException("Expected wizard control: " + name);
        return result[0];
    }

    internal static int RunWizardPreview()
    {
        var ctx = new TrayContext(false, true);
        ctx.ShowTemporaryAlwaysOnDialog(delegate(Form form)
        {
            form.Text += " - " + ctx.L("Preview only", "Solo vista previa");
            var intro = form.Controls[0] as Label;
            if (intro != null) intro.Text = ctx.L("Preview with example data; no power settings change.",
                                                 "Vista previa con datos de ejemplo; no se cambia la energ\u00eda.");
            var start = (Button)FindWizardControl(form, "TemporaryWizardStart");
            var tabs = (TabControl)FindWizardControl(form, "TemporaryWizardTabs");
            foreach (string key in new[] { "WizardRefresh", "WizardCaptureProcess", "WizardCaptureActivity" })
                FindWizardControl(form, key).Enabled = false;
            var safeParent = start.Parent;
            safeParent.Controls.Remove(start);
            form.Disposed += delegate { start.Dispose(); };
            // An invisible button target can never invoke the old session-start handler.
            tabs.SelectedIndexChanged += delegate { if (tabs.SelectedIndex == 2) form.AcceptButton = null; };
            form.ShowDialog();
        });
        return 0;
    }
    private void VerifyWizardLayout(string lang, Action<string, bool> check)
    {
        ShowTemporaryAlwaysOnDialog(delegate(Form form)
        {
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-16000, -16000);
            form.Show();
            Application.DoEvents();
            var tabs = (TabControl)FindWizardControl(form, "TemporaryWizardTabs");
            var end = (ComboBox)FindWizardControl(form, "WizardEndAction");
            var target = (ComboBox)FindWizardControl(form, "WizardWindowTarget");
            var start = (Button)FindWizardControl(form, "TemporaryWizardStart");
            check(lang + " retains three wizard sections", tabs.TabPages.Count == 3);
            check(lang + " default end action is non-destructive", end.SelectedIndex == (int)TemporaryEndAction.Nothing);
            check(lang + " no window selected automatically", target.SelectedIndex == -1);
            tabs.SelectedIndex = 2;
            Application.DoEvents();
            check(lang + " cannot start until a target is chosen", !start.Enabled);
            target.SelectedIndex = 0;
            check(lang + " an explicit window selection enables start", start.Enabled);
            tabs.SelectedIndex = 1;
            Application.DoEvents();
            check(lang + " Enter advances instead of starting from intermediate steps", ((Button)form.AcceptButton).Name == "TemporaryWizardNext");
            check(lang + " all screen controls sit inside the screen step",
                ReferenceEquals(FindWizardControl(form, "AdvancedDisplayOff").Parent, tabs.TabPages[2]) &&
                ReferenceEquals(FindWizardControl(form, "AdvancedScreenSaverEnabled").Parent, tabs.TabPages[2]));
            var summary = (Label)FindWizardControl(form, "TemporaryWizardSummary");
            check(lang + " permanent preview shows the selected target", summary.Text.Contains("Example document"));
            check(lang + " controls fit in the wizard footer", form.ClientRectangle.Contains(summary.Bounds) && form.ClientRectangle.Contains(start.Bounds));
            var process = (RadioButton)FindWizardControl(form, "TemporaryProcessTrigger");
            var transfer = (RadioButton)FindWizardControl(form, "TemporaryActivityTrigger");
            tabs.SelectedIndex = 0;
            process.Checked = true;
            check(lang + " process reveals its picker and hides other pickers",
                FindWizardControl(form, "WizardProcessTarget").Visible && !target.Visible);
            transfer.Checked = true;
            check(lang + " transfer has a separate picker",
                FindWizardControl(form, "WizardActivityTarget").Visible && !FindWizardControl(form, "WizardProcessTarget").Visible);
            tabs.SelectedIndex = 1;
            end.SelectedIndex = (int)TemporaryEndAction.Restart;
            check(lang + " risky endings show a warning",
                FindWizardControl(form, "WizardEndExplanation").Text != "");
            end.SelectedIndex = (int)TemporaryEndAction.Nothing;
            ((RadioButton)FindWizardControl(form, "TemporaryWindowTrigger")).Checked = true;
            if (lang == "Spanish")
            {
                form.ShowInTaskbar = false;
                for (int i = 0; i < tabs.TabPages.Count; i++)
                {
                    tabs.SelectedIndex = i;
                    form.PerformLayout();
                    Application.DoEvents();
                    using (var image = new Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(image, new Rectangle(0, 0, image.Width, image.Height));
                        image.Save(Path.Combine(Application.StartupPath, "Vista-" + (i + 1) + ".png"), ImageFormat.Png);
                    }
                }
            }
            form.Close();
        });
    }
}