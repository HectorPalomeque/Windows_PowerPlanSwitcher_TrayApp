using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

public sealed partial class TrayContext
{
    private readonly HashSet<char> explicitPlanSlots = new HashSet<char>();

    private sealed class PlanEditRow
    {
        public char Key;
        public string Guid, Light, Dark;
        public bool InCycle;
        public bool Explicit;
    }
    private sealed class PlanEditChoice
    {
        public string Guid, Label;
        public override string ToString() { return Label; }
    }

    private List<PlanEditRow> MakePlanDraft()
    {
        var rows = new List<PlanEditRow>();
        foreach (char k in GetNormalizedCycleOrder())
        {
            SlotConfig v = slots[k];
            rows.Add(new PlanEditRow { Key = v.Key, Guid = v.Guid, Light = v.LightIconPath,
                Dark = v.DarkIconPath, InCycle = v.CycleEnabled, Explicit = explicitPlanSlots.Contains(k) });
        }
        return rows;
    }

    private static bool CanAssignPlan(List<PlanEditRow> rows, PlanEditRow target, string guid)
    {
        return string.IsNullOrEmpty(guid) || !rows.Exists(r => r != target &&
            string.Equals(r.Guid, guid, StringComparison.OrdinalIgnoreCase));
    }

    private static char NextDraftSlot(List<PlanEditRow> rows)
    {
        for (char key = 'G'; key <= 'Z'; key++)
            if (!rows.Exists(r => r.Key == key)) return key;
        return '\0';
    }

    private static bool MoveDraftRow(List<PlanEditRow> rows, int row, int offset)
    {
        int target = row + offset;
        if (row < 0 || row >= rows.Count || target < 0 || target >= rows.Count) return false;
        PlanEditRow value = rows[row];
        rows.RemoveAt(row);
        rows.Insert(target, value);
        return true;
    }

    private Dictionary<char, SlotConfig> DraftToSlots(List<PlanEditRow> draft)
    {
        var proposed = new Dictionary<char, SlotConfig>();
        foreach (PlanEditRow row in draft)
        {
            if (!CanAssignPlan(draft, row, row.Guid)) throw new InvalidOperationException(L("A plan may only appear once.", "Un plan solo puede aparecer una vez."));
            proposed.Add(row.Key, new SlotConfig { Key = row.Key, Guid = row.Guid, CycleEnabled = row.InCycle,
                LightIconPath = row.Light, DarkIconPath = row.Dark });
        }
        return proposed;
    }

    private bool StorePlanDraft(List<PlanEditRow> rows)
    {
        var proposed = DraftToSlots(rows);
        var previous = new Dictionary<char, SlotConfig>(slots);
        var previousOrder = new List<char>(cycleOrder);
        var previousExplicit = new HashSet<char>(explicitPlanSlots);
        slots.Clear(); cycleOrder.Clear(); explicitPlanSlots.Clear();
        foreach (PlanEditRow row in rows)
        {
            slots.Add(row.Key, proposed[row.Key]); cycleOrder.Add(row.Key);
            if (row.Explicit) explicitPlanSlots.Add(row.Key);
        }
        if (SaveConfig()) return true;
        slots.Clear(); cycleOrder.Clear(); explicitPlanSlots.Clear();
        foreach (var entry in previous) slots.Add(entry.Key, entry.Value);
        cycleOrder.AddRange(previousOrder);
        explicitPlanSlots.UnionWith(previousExplicit);
        return false;
    }

    private string PlanDraftName(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return L("(No plan assigned)", "(Sin plan asignado)");
        Plan plan = plans.Find(p => string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase));
        return plan == null ? L("(Plan missing in Windows)", "(Plan no disponible en Windows)") : plan.Name;
    }

    private Icon PlanDraftIcon(PlanEditRow row, string variant)
    {
        if (!IsStandardSlot(row.Key))
            return GetCustomTrayIcon(variant == "Light" ? row.Light : row.Dark,32);
        string name = row.Key == _tvSlot ? "TV" : row.Key == 'A' ? "Desktop" : row.Key == 'B' ? "Laptop" :
            row.Key == 'C' ? "Bolt" : row.Key == 'D' ? "Moon" : row.Key == 'E' ? "Balanced" : "EnergySave";
        Icon icon;
        return icons.TryGetValue(name + "." + variant, out icon) ? icon : exeIcon;
    }

    private Stream OpenPlanArtwork(PlanEditRow row, string variant)
    {
        if (IsStandardSlot(row.Key))
        {
            string name = row.Key == _tvSlot ? "TV" : row.Key == 'A' ? "Desktop" : row.Key == 'B' ? "Laptop" :
                row.Key == 'C' ? "Bolt" : row.Key == 'D' ? "Moon" : row.Key == 'E' ? "Balanced" : "EnergySave";
            return typeof(TrayContext).Assembly.GetManifestResourceStream("Icon." + name + "." + variant + ".ico");
        }
        string path = variant == "Light" ? row.Light : row.Dark;
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024) return null;
        return File.OpenRead(path);
    }

    private Bitmap DecodePlanArtwork(PlanEditRow row, string variant)
    {
        if (row == null) return null;
        try
        {
            using (Stream stream = OpenPlanArtwork(row,variant))
                return ReadScaledIconArtwork(stream,32,0);
        }
        catch { return null; }
    }
    private void RenderPlanIcon(PictureBox box, PlanEditRow row, string variant)
    {
        Image old = box.Image;
        Image newImage = DecodePlanArtwork(row,variant);
        if (newImage == null && row != null)
        {
            Icon icon = PlanDraftIcon(row,variant);
            if (icon != null) newImage = icon.ToBitmap();
        }
        box.Image = newImage;
        if (old != null) old.Dispose();
    }
    private void ShowPlanEditor(bool preview = false, Action<Form,List<PlanEditRow>> inspect = null)
    {
        EnsureDefaultSlots();
        EnsurePlanList();
        var rows = MakePlanDraft();
        using (Form f = CreateSettingsForm(L("Plans and icons", "Planes e iconos"), 802, 488))
        {
            f.Name = "PlanEditor";
            var grid = new ListView { Name = "EditorPlans", View = View.Details, FullRowSelect = true,
                MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable };
            grid.Columns.Add("#", 38); grid.Columns.Add(L("Power plan", "Plan de energ\u00eda"), 239);
            grid.Columns.Add(L("In cycle", "En ciclo"), 66);
            PlaceTemporaryControl(grid, f, 14, 54, 362, 346);
            var title = new Label { AutoEllipsis = true,
                Text = L("Move up/down changes the left-click cycle only. The Switch to menu stays in slot order.",
                    "Subir/bajar solo cambia el ciclo del clic izquierdo. El men\u00fa Cambiar a conserva el orden de las ranuras.") };
            PlaceTemporaryControl(title, f, 14, 15, 765, 32);
            var pane = new GroupBox { Text = L("Selected row", "Fila seleccionada") };
            PlaceTemporaryControl(pane, f, 393, 54, 395, 346);
            var description = new Label { AutoEllipsis = true };
            PlaceTemporaryControl(description, pane, 13, 26, 365, 25);
            var planBox = new ComboBox { Name = "EditorAssignment", DropDownStyle = ComboBoxStyle.DropDownList,
                AccessibleName = L("Windows power plan", "Plan de energ\u00eda de Windows") };
            PlaceTemporaryControl(planBox, pane, 13, 54, 367, 27);
            var include = new CheckBox { Name = "EditorInclude", Text = L("Include in left-click cycle", "Incluir en el ciclo de clic izquierdo") };
            PlaceTemporaryControl(include, pane, 13, 94, 364, 26);
            var iconsInfo = new Label { AutoEllipsis = true };
            PlaceTemporaryControl(iconsInfo, pane, 13, 136, 365, 38);
            var lightPreview = new PictureBox { BackColor = Color.FromArgb(43, 47, 55), SizeMode = PictureBoxSizeMode.CenterImage, BorderStyle = BorderStyle.FixedSingle };
            var darkPreview = new PictureBox { BackColor = Color.White, SizeMode = PictureBoxSizeMode.CenterImage, BorderStyle = BorderStyle.FixedSingle };
            PlaceTemporaryControl(lightPreview, pane, 13, 182, 46, 46);
            PlaceTemporaryControl(darkPreview, pane, 13, 238, 46, 46);
            var lightPick = new Button { Text = L("For dark backgrounds...", "Para fondo oscuro...") };
            var darkPick = new Button { Text = L("For light backgrounds...", "Para fondo claro...") };
            var lightClear = new Button { Text = L("Clear", "Quitar") };
            var darkClear = new Button { Text = L("Clear", "Quitar") };
            PlaceTemporaryControl(lightPick, pane, 68, 190, 177, 30);
            PlaceTemporaryControl(darkPick, pane, 68, 246, 177, 30);
            PlaceTemporaryControl(lightClear, pane, 252, 190, 73, 30);
            PlaceTemporaryControl(darkClear, pane, 252, 246, 73, 30);
            var status = new Label { Name = "EditorStatus", AutoEllipsis = true };
            PlaceTemporaryControl(status, pane, 13, 296, 365, 42);

            var up = new Button { Name = "EditorUp", Text = L("Move up", "Subir") };
            var down = new Button { Name = "EditorDown", Text = L("Move down", "Bajar") };
            var add = new Button { Name = "EditorAdd", Text = L("Add row", "Agregar fila") };
            var apply = new Button { Name = "EditorSave", Text = L("Save", "Guardar") };
            if (preview) f.Text += L(" - Preview", " - Vista previa");
            var cancel = new Button { Text = preview ? L("Close", "Cerrar") : L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel };
            PlaceTemporaryControl(up, f, 14, 411, 90, 31);
            PlaceTemporaryControl(down, f, 111, 411, 94, 31);
            PlaceTemporaryControl(add, f, 213, 411, 112, 31);
            PlaceTemporaryControl(apply, f, 565, 445, 105, 30);
            PlaceTemporaryControl(cancel, f, 679, 445, 109, 30);
            f.CancelButton = cancel;
            if (!preview) f.AcceptButton = apply;
            apply.Visible = !preview;

            bool busy = false;
            var tooltips = new ToolTip();
            f.Disposed += delegate
            {
                RenderPlanIcon(lightPreview, null, "Light"); RenderPlanIcon(darkPreview, null, "Dark"); tooltips.Dispose();
            };
            Func<int> index = () => grid.SelectedIndices.Count == 0 ? -1 : grid.SelectedIndices[0];
            Func<PlanEditRow> selected = () => index() >= 0 && index() < rows.Count ? rows[index()] : null;
            Action refreshRows = delegate
            {
                int n = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    PlanEditRow row = rows[i];
                    bool included = row.InCycle && IsListedPlan(row.Guid);
                    ListViewItem item = grid.Items[i];
                    item.Text = included ? (++n).ToString() : "";
                    var p = plans.Find(v => string.Equals(v.Guid,row.Guid,StringComparison.OrdinalIgnoreCase));
                    item.SubItems[1].Text = PlanDraftName(row.Guid) + (p != null && p.IsActive ? L(" (active)", " (activo)") : "");
                    item.SubItems[2].Text = included ? L("Yes", "S\u00ed") : L("No", "No");
                }
            };
            Action showSelection = delegate
            {
                if (busy) return;
                busy = true;
                try
                {
                    PlanEditRow row = selected(); int pos = index();
                    up.Enabled = pos > 0; down.Enabled = pos >= 0 && pos < rows.Count - 1;
                    add.Enabled = NextDraftSlot(rows) != '\0';
                    pane.Enabled = row != null;
                    if (row == null) return;
                    planBox.Items.Clear();
                    planBox.Items.Add(new PlanEditChoice { Guid = "", Label = PlanDraftName("") });
                    foreach (Plan p in plans)
                        if (CanAssignPlan(rows, row, p.Guid))
                            planBox.Items.Add(new PlanEditChoice { Guid = p.Guid, Label = p.Name });
                    if (!string.IsNullOrEmpty(row.Guid) && !IsListedPlan(row.Guid))
                        planBox.Items.Add(new PlanEditChoice { Guid = row.Guid, Label = PlanDraftName(row.Guid) });
                    for (int i = 0; i < planBox.Items.Count; i++)
                        if (string.Equals(((PlanEditChoice)planBox.Items[i]).Guid, row.Guid, StringComparison.OrdinalIgnoreCase))
                        { planBox.SelectedIndex = i; break; }
                    description.Text = L("Slot ", "Ranura ") + row.Key + "  |  " + PlanDraftName(row.Guid);
                    bool standard = IsStandardSlot(row.Key);
                    include.Enabled = IsListedPlan(row.Guid);
                    include.Checked = row.InCycle && include.Enabled;
                    lightPick.Enabled = darkPick.Enabled = !standard;
                    lightClear.Enabled = !standard && !string.IsNullOrEmpty(row.Light);
                    darkClear.Enabled = !standard && !string.IsNullOrEmpty(row.Dark);
                    iconsInfo.Text = standard ? L("Built-in icons for this slot.", "Iconos integrados de esta ranura.")
                        : L("Choose either variant or both. An empty variant uses the default icon.",
                            "Elige una variante o ambas. Una variante vac\u00eda usa el icono predeterminado.");
                    tooltips.SetToolTip(lightPick, row.Light ?? "");
                    tooltips.SetToolTip(darkPick, row.Dark ?? "");
                    status.Text = !string.IsNullOrEmpty(row.Guid) && !IsListedPlan(row.Guid)
                        ? L("This assignment is kept but skipped in the cycle.", "Esta asignaci\u00f3n se conserva, pero se omite en el ciclo.")
                        : L("Plans assigned to another row are not listed.", "No se muestran los planes asignados en otra fila.");
                    RenderPlanIcon(lightPreview, row, "Light");
                    RenderPlanIcon(darkPreview, row, "Dark");
                }
                finally { busy = false; }
            };
            Action<int> redraw = row =>
            {
                busy = true;
                grid.BeginUpdate();
                try
                {
                    grid.Items.Clear();
                    foreach (PlanEditRow v in rows)
                        grid.Items.Add(new ListViewItem(new[] { "", "", "" }) { Tag = v.Key });
                    refreshRows();
                    if (row >= 0 && row < rows.Count)
                    {
                        grid.Items[row].Selected = true;
                        grid.Items[row].Focused = true;
                        grid.Items[row].EnsureVisible();
                    }
                }
                finally { grid.EndUpdate(); busy = false; }
                showSelection();
            };
            grid.SelectedIndexChanged += delegate { showSelection(); };
            planBox.SelectedIndexChanged += delegate
            {
                if (busy) return;
                PlanEditRow row = selected(); var choice = planBox.SelectedItem as PlanEditChoice;
                if (row == null || choice == null || !CanAssignPlan(rows,row,choice.Guid)) return;
                if (!string.Equals(row.Guid,choice.Guid,StringComparison.OrdinalIgnoreCase))
                {
                    row.Guid = choice.Guid; row.Explicit = true;
                    refreshRows(); showSelection();
                }
            };
            include.CheckedChanged += delegate { var row = selected(); if (!busy && row != null) { row.InCycle = include.Checked; refreshRows(); } };
            up.Click += delegate { int n = index(); if (MoveDraftRow(rows,n,-1)) redraw(n-1); };
            down.Click += delegate { int n = index(); if (MoveDraftRow(rows,n,1)) redraw(n+1); };
            add.Click += delegate
            {
                char key = NextDraftSlot(rows);
                if (key == '\0') return;
                rows.Add(new PlanEditRow { Key = key, Guid = "", Light = "", Dark = "", InCycle = true, Explicit = true });
                redraw(rows.Count-1);
            };
            Action<bool> pickIcon = light =>
            {
                var row = selected(); if (row == null || IsStandardSlot(row.Key)) return;
                string path = PickIconFile(light ? L("Select an icon for dark backgrounds", "Elige un icono para fondo oscuro") : L("Select an icon for light backgrounds", "Elige un icono para fondo claro"));
                if (string.IsNullOrEmpty(path)) return;
                if (!AssignIconVariant(row,path,light))
                {
                    status.Text = L("This image could not be opened as an icon.", "No se pudo abrir esta imagen como icono.");
                    return;
                }
                showSelection();
            };
            lightPick.Click += delegate { pickIcon(true); }; darkPick.Click += delegate { pickIcon(false); };
            lightClear.Click += delegate { var row = selected(); if (row != null) { row.Light = ""; showSelection(); } };
            darkClear.Click += delegate { var row = selected(); if (row != null) { row.Dark = ""; showSelection(); } };
            apply.Click += delegate
            {
                if (preview) return;
                try
                {
                    if (!StorePlanDraft(rows)) throw new IOException(L("Could not save preferences; previous settings were kept.",
                                                          "No se pudieron guardar los ajustes. Se conservaron los anteriores."));
                    UpdateTrayIcon();
                    f.DialogResult = DialogResult.OK;
                }
                catch (Exception ex) { MessageBox.Show(f, ex.Message, f.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            redraw(Math.Max(0, rows.FindIndex(r => string.Equals(r.Guid, activeGuid, StringComparison.OrdinalIgnoreCase))));
            if (inspect == null) f.ShowDialog(); else inspect(f,rows);
        }
    }

    internal static int RunPlansPreview()
    {
        new TrayContext(false, true).ShowPlanEditor(true);
        return 0;
    }

    private void VerifyPlanEditor(string lang, Action<string,bool> check)
    {
        int beforeSlots = slots.Count;
        var originalOrder = GetNormalizedCycleOrder();
        ShowPlanEditor(true, delegate(Form f, List<PlanEditRow> rows)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-16000, -16000);
            f.Show();
            Application.DoEvents();
            var grid = (ListView)FindWizardControl(f, "EditorPlans");
            check(lang + " editor lists all existing slots", grid.Items.Count == beforeSlots);
            check(lang + " draft preserves existing order", string.Join("", originalOrder) == string.Join("", rows.ConvertAll(v => v.Key)));
            check(lang + " built-in is not modified by opening editor", slots['A'].Guid == rows.Find(v => v.Key == 'A').Guid);
            var assigned = rows.Find(v => !string.IsNullOrEmpty(v.Guid));
            var another = rows.Find(v => v != assigned);
            check(lang + " duplicate assignment rejected", assigned != null && another != null && !CanAssignPlan(rows, another, assigned.Guid));
            int n = rows.Count;
            var old = DraftToSlots(rows);
            check(lang + " round trip retains plan IDs and icon paths", old['A'].Guid == slots['A'].Guid && old['A'].LightIconPath == slots['A'].LightIconPath);
            if (lang == "Spanish")
            {
                using (var bitmap = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                    bitmap.Save(Path.Combine(Application.StartupPath, "Vista-Planes.png"), ImageFormat.Png);
                }
            }
            ((Button)FindWizardControl(f,"EditorAdd")).PerformClick();
            check(lang + " adding a row changes only the draft", rows.Count == n+1 && slots.Count == beforeSlots);
            char last = rows[rows.Count-1].Key;
            ((Button)FindWizardControl(f,"EditorUp")).PerformClick();
            check(lang + " move up changes cycle order", rows[rows.Count-2].Key == last);
            using (var decoded = DecodePlanArtwork(rows.Find(r => r.Key == 'C'), "Light"))
                check(lang + " embedded light icon decodes as PNG", decoded != null && decoded.Width == 32);
            check(lang + " preview has no save action", !FindWizardControl(f,"EditorSave").Visible);
            var firstAssigned = rows.FindIndex(r => !string.IsNullOrEmpty(r.Guid));
            grid.Items[firstAssigned].Selected = true;
            var box = (CheckBox)FindWizardControl(f,"EditorInclude");
            bool initial = rows[firstAssigned].InCycle;
            box.Checked = !initial;
            check(lang + " changing cycle participation keeps the live entry", rows[firstAssigned].InCycle != initial && slots[rows[firstAssigned].Key].CycleEnabled == initial);
            f.Close();
        });
        check(lang + " closing preview keeps the live cycle intact", string.Join("", originalOrder) == string.Join("",GetNormalizedCycleOrder()));
    }
}