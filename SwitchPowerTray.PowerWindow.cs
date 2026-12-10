using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

public sealed partial class TrayContext
{
    private sealed class PowerWindowField
    {
        internal readonly string Key, Label;
        internal readonly Guid Group, Setting;
        internal readonly bool IsAction;
        internal PowerWindowField(string key, string label, Guid group, Guid setting, bool action)
        { Key = key; Label = label; Group = group; Setting = setting; IsAction = action; }
    }

    private sealed class PowerWindowChoice
    {
        internal readonly uint Value;
        internal readonly string Label;
        internal readonly bool Custom;
        internal PowerWindowChoice(uint value, string label, bool custom = false)
        { Value = value; Label = label; Custom = custom; }
        public override string ToString() { return Label; }
    }

    private sealed class PowerWindowPlan
    {
        internal readonly Guid Id;
        internal readonly string Label;
        internal PowerWindowPlan(Guid id, string label) { Id = id; Label = label; }
        public override string ToString() { return Label; }
    }

    private sealed class PowerWindowCell
    {
        internal PowerWindowField Field;
        internal bool AC;
        internal ComboBox Box;
        internal uint Current, Draft;
    }

    private static readonly uint[] PowerWindowMinutes = { 0, 1, 2, 3, 5, 10, 15, 20, 30, 60, 120 };

    private ToolStripMenuItem BuildPowerSettingsWindowItem()
    {
        return new ToolStripMenuItem(L("Windows power settings...", "Energ\u00eda de Windows..."), null,
            delegate { CloseContextMenu(); ShowPowerSettingsWindow(); }) { Name = "PowerSettingsWindow" };
    }

    private PowerWindowField[] PowerWindowFields()
    {
        return new[] {
            new PowerWindowField("PowerButton", L("Power button", "Bot\u00f3n de encendido"), SUB_BUTTONS, SET_PBUTTON, true),
            new PowerWindowField("SleepButton", L("Sleep button", "Bot\u00f3n de suspensi\u00f3n"), SUB_BUTTONS, SET_SBUTTON, true),
            new PowerWindowField("Lid", L("Closing the lid", "Al cerrar la tapa"), SUB_BUTTONS, SET_LID, true),
            new PowerWindowField("Display", L("Turn off display after", "Apagar la pantalla tras"), SUB_VIDEO, SET_VIDEOIDLE, false),
            new PowerWindowField("LockDisplay", L("Turn off display when locked", "Apagar la pantalla al bloquear"), SUB_VIDEO, SET_VIDEOCONLOCK, false),
            new PowerWindowField("Sleep", L("Sleep after", "Suspender despu\u00e9s de"), SUB_SLEEP, SET_SLEEPIDLE, false),
            new PowerWindowField("Hibernate", L("Hibernate after", "Hibernar despu\u00e9s de"), SUB_SLEEP, SET_HIBERNATEIDLE, false),
            new PowerWindowField("Unattended", L("Unattended sleep timeout", "Tiempo de suspensi\u00f3n desatendida"), SUB_SLEEP, SET_UNATTENDSLEEP, false)
        };
    }

    private string PowerWindowTimeLabel(uint seconds)
    {
        if (seconds == 0) return L("Never", "Nunca");
        if (seconds % 60 == 0) return (seconds / 60).ToString(CultureInfo.CurrentCulture) + " min";
        if (seconds < 60) return seconds.ToString(CultureInfo.CurrentCulture) + " s";
        return (seconds / 60).ToString(CultureInfo.CurrentCulture) + " min " + (seconds % 60).ToString(CultureInfo.CurrentCulture) + " s";
    }

    private void PopulatePowerWindowCell(PowerWindowCell cell)
    {
        cell.Box.Items.Clear();
        bool available = cell.Current != uint.MaxValue;
        cell.Box.Enabled = available;
        if (!available)
        {
            cell.Box.Items.Add(new PowerWindowChoice(uint.MaxValue, L("Unavailable", "No disponible")));
            cell.Box.SelectedIndex = 0;
            return;
        }
        if (cell.Field.IsAction)
        {
            foreach (var action in new[] { ButtonLidAction.DoNothing, ButtonLidAction.Sleep, ButtonLidAction.Hibernate, ButtonLidAction.Shutdown })
                cell.Box.Items.Add(new PowerWindowChoice((uint)action, ActionName((uint)action)));
            if (cell.Draft > (uint)ButtonLidAction.Shutdown)
                cell.Box.Items.Add(new PowerWindowChoice(cell.Draft, L("Other (Windows value ", "Otro (valor de Windows ") + cell.Draft + ")"));
        }
        else
        {
            foreach (uint min in PowerWindowMinutes)
                cell.Box.Items.Add(new PowerWindowChoice(min * 60, PowerWindowTimeLabel(min * 60)));
            if (Array.IndexOf(PowerWindowMinutes, cell.Draft / 60) < 0 || cell.Draft % 60 != 0)
                cell.Box.Items.Add(new PowerWindowChoice(cell.Draft, PowerWindowTimeLabel(cell.Draft)));
            cell.Box.Items.Add(new PowerWindowChoice(0, L("Custom...", "Personalizado..."), true));
        }
        for (int i = 0; i < cell.Box.Items.Count; i++)
        {
            var choice = (PowerWindowChoice)cell.Box.Items[i];
            if (!choice.Custom && choice.Value == cell.Draft)
            { cell.Box.SelectedIndex = i; return; }
        }
    }

    private uint? PromptPowerWindowTime(Form owner, uint current)
    {
        using (var f = CreateSettingsForm(L("Custom timeout", "Tiempo personalizado"), 360, 168))
        {
            f.StartPosition = FormStartPosition.CenterParent;
            var minutes = new NumericUpDown { Left = 16, Top = 65, Width = 140, Maximum = uint.MaxValue / 60, Value = current / 60 };
            var seconds = new NumericUpDown { Left = 174, Top = 65, Width = 100, Maximum = 59, Value = current % 60 };
            minutes.AccessibleName = L("Minutes", "Minutos"); seconds.AccessibleName = L("Seconds", "Segundos");
            var ok = new Button { Left = 139, Top = 118, Width = 96, Height = 30, Text = L("OK", "Aceptar") };
            var cancel = new Button { Left = 243, Top = 118, Width = 96, Height = 30, Text = L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel };
            f.Controls.AddRange(new Control[] {
                new Label { Left = 16, Top = 12, Width = 326, Height = 34, Text = L("Use 0 minutes and 0 seconds for Never.", "Usa 0 minutos y 0 segundos para Nunca.") },
                new Label { Left = 16, Top = 43, AutoSize = true, Text = minutes.AccessibleName }, minutes,
                new Label { Left = 174, Top = 43, AutoSize = true, Text = seconds.AccessibleName }, seconds, ok, cancel
            });
            ok.Click += delegate {
                if (minutes.Value * 60 + seconds.Value >= uint.MaxValue)
                {
                    MessageBox.Show(f, L("The timeout is too large.", "El tiempo es demasiado largo."), f.Text);
                    return;
                }
                f.DialogResult = DialogResult.OK;
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            return f.ShowDialog(owner) == DialogResult.OK ? (uint?)(minutes.Value * 60 + seconds.Value) : null;
        }
    }

    private void ShowPowerSettingsWindow()
    {
        EnsurePlanList();
        var available = new List<PowerWindowPlan>();
        Guid preferred = Guid.Empty;
        foreach (Plan p in plans)
        {
            Guid id;
            if (!Guid.TryParse(p.Guid, out id)) continue;
            if (p.IsActive) preferred = id;
            available.Add(new PowerWindowPlan(id, p.Name + (p.IsActive ? L(" (active)", " (activo)") : "")));
        }
        using (var f = CreatePowerSettingsWindow(available, preferred,
            (id, field, ac) => field.IsAction ? ReadAction(id, field.Setting, ac) : ReadTimeoutSeconds(id, field.Group, field.Setting, ac),
            (id, field, ac, value) => TryWritePowerSetting(id, field.Group, field.Setting, ac, value),
            OnOpenPowerOptions))
        {
            f.ShowDialog();
        }
    }

    private Form CreatePowerSettingsWindow(List<PowerWindowPlan> plansForWindow, Guid preferred,
        Func<Guid, PowerWindowField, bool, uint> read, Func<Guid, PowerWindowField, bool, uint, bool> write, EventHandler openWindows)
    {
        var f = CreateSettingsForm(L("Windows power settings", "Energ\u00eda de Windows"), 730, 507);
        // Keep the buttons reachable even if the settings grid needs to scroll at high DPI.
        f.FormBorderStyle = FormBorderStyle.Sizable;
        f.MinimumSize = new Size(555, 310);
        f.MaximizeBox = true;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12, 10, 12, 10), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        f.Controls.Add(layout);

        var selector = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1 };
        selector.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selector.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var planBox = new ComboBox { Name = "PowerPlanSelector", AccessibleName = L("Power plan", "Plan de energ\u00eda"), Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        selector.Controls.Add(new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = planBox.AccessibleName + ":" }, 0, 0);
        selector.Controls.Add(planBox, 1, 0);
        layout.Controls.Add(selector, 0, 0);

        var help = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 5, 3, 7),
            Text = L("Edit either power source without changing which plan is active.", "Edita ambas fuentes de energ\u00eda sin cambiar el plan activo.") };
        layout.Controls.Add(help, 0, 1);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var table = new TableLayoutPanel { Name = "PowerSettingsGrid", Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 0, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
        scroll.Controls.Add(table); layout.Controls.Add(scroll, 0, 2);

        var status = new Label { Name = "PowerSettingsStatus", Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(3, 8, 3, 4) };
        layout.Controls.Add(status, 0, 3);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Name = "PowerSettingsClose", AutoSize = true, MinimumSize = new Size(90, 29), Text = L("Close", "Cerrar"), DialogResult = DialogResult.Cancel };
        var apply = new Button { Name = "PowerSettingsApply", AutoSize = true, MinimumSize = new Size(90, 29), Text = L("Apply", "Aplicar") };
        var windows = new Button { Name = "OpenWindowsPowerOptions", AutoSize = true, MinimumSize = new Size(90, 29), Text = L("Open Windows Power Options...", "Abrir opciones de energ\u00eda de Windows...") };
        windows.Click += openWindows;
        buttons.Controls.AddRange(new Control[] { close, apply, windows });
        layout.Controls.Add(buttons, 0, 4);
        f.CancelButton = close;
        // Enter in a drop-down should select a value, not automatically apply it.

        var cells = new List<PowerWindowCell>();
        var headings = new[] { L("Setting", "Ajuste"), L("Plugged in", "Con corriente"), L("On battery", "Con bater\u00eda") };
        var sectionFont = new Font(f.Font, FontStyle.Bold);
        f.Disposed += delegate { sectionFont.Dispose(); };
        for (int i = 0; i < headings.Length; ++i)
            table.Controls.Add(new Label { Name = "PowerHeading" + i, Text = headings[i], Font = sectionFont, AutoSize = true, Margin = new Padding(4, 4, 4, 4) }, i, 0);
        int row = 1;
        var fields = PowerWindowFields();
        for (int index = 0; index < fields.Length; ++index)
        {
            if (index == 0 || index == 3)
            {
                var section = new Label { Text = index == 0 ? L("Buttons and lid", "Botones y tapa") : L("Display and sleep", "Pantalla y suspensi\u00f3n"),
                    Font = sectionFont, AutoSize = true, Margin = new Padding(4, 7, 4, 4) };
                table.Controls.Add(section, 0, row++); table.SetColumnSpan(section, 3);
            }
            var field = fields[index];
            table.Controls.Add(new Label { Text = field.Label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoSize = true, Margin = new Padding(4, 3, 4, 3) }, 0, row);
            for (int i = 0; i < 2; ++i)
            {
                var box = new ComboBox { Name = "Power" + field.Key + (i == 0 ? "AC" : "DC"),
                    AccessibleName = field.Label + " \u2014 " + headings[i + 1],
                    DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
                var cell = new PowerWindowCell { Field = field, AC = i == 0, Box = box, Current = uint.MaxValue, Draft = uint.MaxValue };
                cells.Add(cell); table.Controls.Add(box, i + 1, row);
            }
            ++row;
        }
        table.RowCount = row;
        for (int i = 0; i < row; ++i) table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        int selected = -1;
        bool updating = false;
        Func<bool> dirty = delegate { return cells.Exists(c => c.Draft != c.Current); };
        Action showDirty = delegate {
            apply.Enabled = selected >= 0 && dirty();
            status.Text = selected < 0 ? L("No Windows power plans were found.", "No se encontraron planes de energ\u00eda.") :
                dirty() ? L("Changes not applied yet.", "Cambios a\u00fan sin aplicar.") : L("No pending changes.", "No hay cambios pendientes.");
        };
        Func<bool> confirmDiscard = delegate {
            return !dirty() || MessageBox.Show(f, L("Discard changes that have not been applied?", "\u00bfDescartar los cambios sin aplicar?"), f.Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        };
        Action<int> loadPlan = i => {
            updating = true;
            try
            {
                selected = i;
                foreach (var c in cells)
                {
                    c.Current = c.Draft = i < 0 ? uint.MaxValue : read(plansForWindow[i].Id, c.Field, c.AC);
                    PopulatePowerWindowCell(c);
                }
            }
            finally { updating = false; }
            showDirty();
        };
        foreach (var cell in cells)
        {
            cell.Box.SelectionChangeCommitted += delegate {
                if (updating) return;
                var choice = cell.Box.SelectedItem as PowerWindowChoice;
                if (choice == null) return;
                if (choice.Custom)
                {
                    var value = PromptPowerWindowTime(f, cell.Draft);
                    if (value.HasValue) cell.Draft = value.Value;
                    PopulatePowerWindowCell(cell);
                }
                else cell.Draft = choice.Value;
                showDirty();
            };
        }
        planBox.SelectedIndexChanged += delegate {
            if (updating) return;
            if (!confirmDiscard())
            {
                updating = true;
                try { planBox.SelectedIndex = selected; }
                finally { updating = false; }
                return;
            }
            loadPlan(planBox.SelectedIndex);
        };
        apply.Click += delegate {
            if (selected < 0 || !dirty()) return;
            var plan = plansForWindow[selected];
            int failed = 0, changedOutside = 0;
            foreach (var c in cells)
            {
                if (c.Draft == c.Current) continue;
                uint actual = read(plan.Id, c.Field, c.AC);
                if (actual == c.Draft) c.Current = actual;
                else if (actual != c.Current)
                {
                    ++changedOutside; c.Current = c.Draft = actual; PopulatePowerWindowCell(c);
                }
                else if (write(plan.Id, c.Field, c.AC, c.Draft) && read(plan.Id, c.Field, c.AC) == c.Draft)
                    c.Current = c.Draft;
                else
                {
                    ++failed;
                    // A failed refresh may follow a successful store. Re-read actual data and do not claim success.
                    uint readBack = read(plan.Id, c.Field, c.AC);
                    if (readBack == uint.MaxValue)
                    {
                        c.Current = c.Draft = readBack; PopulatePowerWindowCell(c);
                    }
                    else if (readBack != c.Draft)
                    {
                        c.Current = readBack;
                    }
                }
            }
            showDirty();
            status.Text = failed > 0 || changedOutside > 0
                ? L("Unconfirmed: " + failed + "; changed outside this window: " + changedOutside + ". Review the values.",
                    "Sin confirmar: " + failed + "; cambiaron fuera de esta ventana: " + changedOutside + ". Revisa los valores.")
                : L("Changes verified in Windows.", "Cambios verificados en Windows.");
        };
        f.FormClosing += delegate(object sender, FormClosingEventArgs e) { if (!confirmDiscard()) e.Cancel = true; };
        planBox.Items.AddRange(plansForWindow.ToArray());
        planBox.Enabled = plansForWindow.Count > 0;
        if (plansForWindow.Count > 0)
        {
            int i = plansForWindow.FindIndex(p => p.Id == preferred);
            planBox.SelectedIndex = Math.Max(0, i);
        }
        else loadPlan(-1);
        return f;
    }

    private void VerifyPowerSettingsWindow(string lang, Action<string, bool> check)
    {
        Guid first = new Guid("7ddb0ca8-ee05-4667-9b6f-64dade310085");
        Guid active = new Guid("5c1e411c-058a-4a0d-a33f-c35d2fb35a8b");
        var sample = new List<PowerWindowPlan> { new PowerWindowPlan(first, "First plan"), new PowerWindowPlan(active, "Active plan") };
        int writes = 0, opens = 0;
        uint stored = (uint)ButtonLidAction.Sleep;
        bool lastSource = false;
        Func<Guid, PowerWindowField, bool, uint> read = (plan, field, ac) =>
            field.Key == "Lid" && !ac ? uint.MaxValue : field.IsAction ? stored : ac ? 150U : 0U;
        using (var form = CreatePowerSettingsWindow(sample, active, read, (plan, field, ac, value) => {
            ++writes; stored = value; lastSource = plan == active && ac && field.Key == "PowerButton"; return true;
        }, delegate { ++opens; }))
        {
            var combo = (ComboBox)form.Controls.Find("PowerPlanSelector", true)[0];
            var field = (ComboBox)form.Controls.Find("PowerPowerButtonAC", true)[0];
            var dc = (ComboBox)form.Controls.Find("PowerPowerButtonDC", true)[0];
            var lidDC = (ComboBox)form.Controls.Find("PowerLidDC", true)[0];
            var displayAC = (ComboBox)form.Controls.Find("PowerDisplayAC", true)[0];
            var displayDC = (ComboBox)form.Controls.Find("PowerDisplayDC", true)[0];
            var apply = (Button)form.Controls.Find("PowerSettingsApply", true)[0];
            var status = (Label)form.Controls.Find("PowerSettingsStatus", true)[0];
            var windows = (Button)form.Controls.Find("OpenWindowsPowerOptions", true)[0];
            check(lang + " power window opens on active plan and offers all plans", combo.Items.Count == 2 && combo.SelectedIndex == 1);
            check(lang + " eight power settings have distinct source columns",
                Array.TrueForAll(PowerWindowFields(), d => form.Controls.Find("Power" + d.Key + "AC", true).Length == 1 && form.Controls.Find("Power" + d.Key + "DC", true).Length == 1));
            check(lang + " per-source unavailable values are disabled", !lidDC.Enabled && field.Enabled && dc.Enabled);
            check(lang + " exact custom timeout and existing presets preserved",
                ((PowerWindowChoice)displayAC.SelectedItem).Value == 150 && ((PowerWindowChoice)displayDC.SelectedItem).Value == 0 &&
                displayAC.Items.Count == PowerWindowMinutes.Length + 2 && ((PowerWindowChoice)displayDC.Items[displayDC.Items.Count - 1]).Custom);
            check(lang + " no power writes on open", !apply.Enabled && writes == 0);
            var committed = typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var click = typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            field.SelectedIndex = 2;
            committed.Invoke(field, new object[] { EventArgs.Empty });
            check(lang + " choosing a power action is staged", writes == 0 && apply.Enabled && ((PowerWindowChoice)dc.SelectedItem).Value == (uint)ButtonLidAction.Sleep);
            click.Invoke(apply, new object[] { EventArgs.Empty });
            check(lang + " Apply writes only changed setting and source", writes == 1 && lastSource && stored == (uint)ButtonLidAction.Hibernate && !apply.Enabled && status.Text == L("Changes verified in Windows.", "Cambios verificados en Windows."));
            click.Invoke(windows, new object[] { EventArgs.Empty });
            check(lang + " Windows power settings button keeps native link", opens == 1);
        }
    }
}
