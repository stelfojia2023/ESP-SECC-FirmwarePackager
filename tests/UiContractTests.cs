using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

// In-process form contract and render checks. NOT a substitute for interactive Windows release tests.
internal static class UiContractTests
{
    private static double ChannelLuminance(byte channel)
    {
        double value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
    private static double Luminance(Color color)
    { return 0.2126 * ChannelLuminance(color.R) + 0.7152 * ChannelLuminance(color.G) + 0.0722 * ChannelLuminance(color.B); }
    private static double Contrast(Color a, Color b)
    { double x = Luminance(a), y = Luminance(b); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
    private static Color SkinColor(Type tokens, string name)
    {
        FieldInfo field = tokens.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(field != null && field.FieldType == typeof(Color), "skin token exists " + name);
        return (Color)field.GetValue(null);
    }
    private static void PaintSkinControl(Control control, Bitmap image)
    {
        using (Graphics graphics = Graphics.FromImage(image))
        using (PaintEventArgs paint = new PaintEventArgs(graphics, new Rectangle(Point.Empty, image.Size)))
        {
            control.GetType().GetMethod("OnPaintBackground", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(control, new object[] { paint });
            control.GetType().GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(control, new object[] { paint });
        }
    }
    private static void TestSilverSkin(Assembly app, Form form, string work)
    {
        Type tokens = app.GetType("SeccFirmwarePackager.UiColors", true);
        string[] tokenNames = { "Canvas", "Card", "Field", "Ink", "Muted", "Border", "ButtonPrimary", "ButtonSecondary", "ButtonIcon" };
        System.Collections.Generic.Dictionary<string, Color> colors = new System.Collections.Generic.Dictionary<string, Color>();
        StringBuilder report = new StringBuilder();
        report.AppendLine("Contrast uses sRGB relative luminance. Renders below are synthetic pixel/font-scaled control paint tests, NOT actual Windows OS DPI switching.");
        foreach (string name in tokenNames)
        {
            colors[name] = SkinColor(tokens, name);
            Assert(colors[name].A == 255, "opaque skin token " + name);
            report.AppendLine(name + "=" + ColorTranslator.ToHtml(colors[name]));
        }
        Color error = SkinColor(tokens, "Error");
        foreach (string surface in new[] { "Canvas", "Card", "Field" })
        {
            foreach (string text in new[] { "Ink", "Muted" })
            {
                double ratio = Contrast(colors[text], colors[surface]);
                report.AppendLine(text + "/" + surface + "=" + ratio.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                Assert(ratio >= 4.5, "text contrast >=4.5 " + text + "/" + surface + " actual=" + ratio);
            }
            double errorRatio = Contrast(error, colors[surface]);
            report.AppendLine("Error/" + surface + "=" + errorRatio.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
            Assert(errorRatio >= 4.5, "error contrast >=4.5 on " + surface);
        }
        foreach (string surface in new[] { "ButtonPrimary", "ButtonSecondary", "ButtonIcon" })
        {
            string text = surface == "ButtonIcon" ? "Muted" : "Ink";
            double ratio = Contrast(colors[text], colors[surface]);
            report.AppendLine(text + "/" + surface + "=" + ratio.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
            Assert(ratio >= 4.5, "actual button text contrast >=4.5 " + text + "/" + surface);
        }
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            float scale = dpi / 96F;
            using (Control card = (Control)Activator.CreateInstance(app.GetType("SeccFirmwarePackager.SectionCard"), true))
            using (Control primary = (Control)Activator.CreateInstance(app.GetType("SeccFirmwarePackager.RaisedButton"), true))
            using (Control secondary = (Control)Activator.CreateInstance(app.GetType("SeccFirmwarePackager.RaisedButton"), true))
            using (Font font = new Font(form.Font.FontFamily, form.Font.SizeInPoints * 96F / 72F * scale, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                card.Size = new Size((int)(440 * scale), (int)(140 * scale)); card.BackColor = colors["Canvas"];
                Control[] buttons = { primary, secondary };
                for (int i = 0; i < buttons.Length; i++)
                {
                    Control button = buttons[i]; button.Font = font; button.Text = i == 0 ? "包生成" : "包校验";
                    button.BackColor = colors[i == 0 ? "ButtonPrimary" : "ButtonSecondary"]; button.ForeColor = colors["Ink"];
                    button.Size = new Size((int)(180 * scale), (int)(40 * scale));
                    button.Location = new Point((int)((24 + i * 200) * scale), (int)(45 * scale));
                    card.Controls.Add(button);
                    Assert(card.ClientRectangle.Contains(button.Bounds), "button within simulated card " + dpi + "/" + i);
                    using (Bitmap bitmap = new Bitmap(button.Width, button.Height))
                    {
                        bitmap.SetResolution(dpi, dpi);
                        using (Graphics graphics = Graphics.FromImage(bitmap))
                        {
                            SizeF text = graphics.MeasureString(button.Text, font);
                            Assert(text.Width < button.Width - 12 * scale && text.Height < button.Height - 8 * scale,
                                "button text fits simulated DPI " + dpi + "/" + i);
                        }
                        PaintSkinControl(button, bitmap);
                        using (Bitmap parentSurface = new Bitmap(card.Width, card.Height))
                        {
                            parentSurface.SetResolution(dpi, dpi); PaintSkinControl(card, parentSurface);
                            Color expected = parentSurface.GetPixel(button.Left, button.Top);
                            Color actual = bitmap.GetPixel(0, 0);
                            Assert(Math.Abs(actual.R - expected.R) <= 2 && Math.Abs(actual.G - expected.G) <= 2 && Math.Abs(actual.B - expected.B) <= 2,
                                "button corner preserves actual parent surface " + dpi + "/" + i);
                        }
                        bitmap.Save(Path.Combine(work, "skin-button-" + i + "-simulated-" + dpi + "dpi.png"));
                    }
                }
                using (Bitmap bitmap = new Bitmap(card.Width, card.Height))
                {
                    bitmap.SetResolution(dpi, dpi); PaintSkinControl(card, bitmap);
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                        foreach (Control button in buttons)
                            using (Bitmap face = new Bitmap(button.Width, button.Height))
                            { face.SetResolution(dpi, dpi); PaintSkinControl(button, face); graphics.DrawImageUnscaled(face, button.Location); }
                    Assert(bitmap.GetPixel(0, 0).ToArgb() == colors["Canvas"].ToArgb(), "card paint stays inside corner bounds " + dpi);
                    bitmap.Save(Path.Combine(work, "skin-card-simulated-" + dpi + "dpi.png"));
                }
            }
            report.AppendLine("Rendered card and primary/secondary buttons at synthetic " + dpi + " DPI; bounds and text fit checked.");
        }
        File.WriteAllText(Path.Combine(work, "skin-validation.txt"), report.ToString());
    }
    private static int assertions;
    private static void Assert(bool value, string message) { assertions++; if (!value) throw new Exception(message); }
    private static string Digest(string value)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }
    private static Control FindTree(Control root, string name)
    {
        if (root.Name == name) return root;
        foreach (Control child in root.Controls) { Control found = FindTree(child, name); if (found != null) return found; }
        return null;
    }
    private static Control Find(Control root, string name) { return FindTree(root, name); }
    private static void WaitFor(Func<bool> condition, string message)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            Application.DoEvents();
            System.Threading.Thread.Sleep(10);
        }
        Assert(condition(), message);
    }
    private static void CheckHelpLayout(Form form)
    {
        Control help = Find(form, "HelpButton");
        Control folder = Find(form, "BrowseFolder");
        Control card = Find(form, "AutoLoadCard");
        Control nav = Find(form, "PageNavigation");
        Control pack = Find(form, "PackPageTab");
        Control upgrade = Find(form, "UpgradePageTab");
        Assert(help != null && folder != null && card != null && nav != null && nav.Contains(help) && !card.Contains(help), "help is in page navigation");
        Assert(Find(form, "HelpStrip") == null, "help does not occupy a separate row");
        Assert(help.Text == "! 操作说明" && help.Size == new Size(180, 40), "help uses the requested exclamation and label");
        Assert(pack.Size == new Size(180, 40) && upgrade.Size == pack.Size && Math.Abs(pack.Font.Size - 10.5F) < 0.01F &&
            Math.Abs(upgrade.Font.Size - 10.5F) < 0.01F, "main navigation uses uniform large buttons and text");
        Assert(pack.Font.Bold && !upgrade.Font.Bold, "selected page has stronger text");
        Assert(help.Parent == upgrade.Parent && upgrade.Bounds.Right <= help.Bounds.Left && upgrade.Bounds.Top == help.Bounds.Top,
            "help is immediately after upgrade on the same row");
        TableLayoutPanel folderLine = (TableLayoutPanel)Find(form, "FolderPath").Parent.Parent;
        Assert(folderLine.ColumnCount == 2 && folderLine.GetControlFromPosition(1, 0) == folder, "folder row releases the old help column");
        Assert(help.Parent.ClientRectangle.Contains(help.Bounds), "help fits within its row");
        Rectangle a = help.RectangleToScreen(help.ClientRectangle);
        Rectangle b = folder.RectangleToScreen(folder.ClientRectangle);
        Assert(!a.IntersectsWith(b), "help and folder selection do not overlap");
        Assert(form.RectangleToScreen(form.ClientRectangle).Contains(a), "help is within the window viewport");
        Control firstCard = Find(form, "FirmwareCard_PFC");
        Rectangle navBounds = pack.RectangleToScreen(pack.ClientRectangle);
        Rectangle cardBounds = firstCard.RectangleToScreen(firstCard.ClientRectangle);
        Assert(Math.Abs(navBounds.Left - cardBounds.Left) <= 2 && cardBounds.Top >= navBounds.Bottom &&
            cardBounds.Top - navBounds.Bottom <= 12, "navigation aligns with and sits close to content");
        foreach (Control button in new[] { pack, upgrade, help })
        {
            Size normal = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            using (Font enlarged = new Font(button.Font.FontFamily, button.Font.Size * 1.25F, button.Font.Style))
            {
                Size larger = TextRenderer.MeasureText(button.Text, enlarged, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                Assert(button.ClientSize.Width >= Math.Max(normal.Width, larger.Width) + 12 &&
                    button.ClientSize.Height >= Math.Max(normal.Height, larger.Height) + 4, "navigation caption fits normal and 125 percent font");
            }
        }
    }
    private static void CheckCompactLayout(Form form)
    {
        CheckHelpLayout(form);
        Control typeCard = Find(form, "FirmwareCard_ESP32");
        Label type = null;
        foreach (Control c in typeCard.Controls[0].Controls)
            if (c is Label && c.Text == "ESP32") type = (Label)c;
        Assert(type != null, "ESP32 label exists");
        Size textSize = TextRenderer.MeasureText(type.Text, type.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        Assert(type.ClientSize.Width >= textSize.Width + 4 && type.ClientSize.Height >= textSize.Height, "ESP32 fits on one line");
        using (Font enlarged = new Font(type.Font.FontFamily, type.Font.Size * 1.25F, type.Font.Style))
        {
            Size larger = TextRenderer.MeasureText(type.Text, enlarged, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            Assert(type.ClientSize.Width >= larger.Width + 4, "ESP32 has room for enlarged text");
        }
        int buttonWidth = Find(form, "AutoLoadButton").Width;
        foreach (string name in new[] { "AutoLoadButton", "ClearAllButton", "HeaderViewButton", "BuildButton", "FtpDirectoryButton", "FtpUploadButton" })
        {
            Control button = Find(form, name);
            Size caption = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            Assert(Math.Abs(button.Width - buttonWidth) <= 1 && button.Width <= button.Height * 5, "compact uniform action " + name);
            Assert(button.ClientSize.Width >= caption.Width + 12 && button.Parent.ClientRectangle.Contains(button.Bounds), "action caption and hit area fit " + name);
        }
        Control header = Find(form, "HeaderViewButton");
        Control build = Find(form, "BuildButton");
        Assert(header.Parent == build.Parent && header.Bounds.Top == build.Bounds.Top &&
            !header.Bounds.IntersectsWith(build.Bounds) && header.Size == build.Size, "header and build share a row and size");
        Control directory = Find(form, "FtpDirectoryButton");
        Control upload = Find(form, "FtpUploadButton");
        Assert(directory.Text == "打开 FTP 目录" && directory.Parent == upload.Parent && directory.Bounds.Top == upload.Bounds.Top &&
            directory.Bounds.Right <= upload.Bounds.Left && directory.Size == upload.Size, "directory button is left of upload and shares its size");
        Assert(Find(form, "PackageCard").Contains(header) && !Find(form, "OperationResultCard").Contains(header),
            "header action is inside the package card");
        Assert(Find(form, "OpenVerifyButton") == null, "standalone package verification button is removed");
        RichTextBox result = (RichTextBox)Find(form, "ResultDetails");
        Assert(result.ClientSize.Height >= result.Font.Height * 10, "compact results still show ten lines: actual=" + result.ClientSize.Height + ", required=" + result.Font.Height * 10);
    }
    private static void TestUiRefinement(Form form)
    {
        Color canvas = form.BackColor;
        Control card = Find(form, "FirmwareCard_PFC");
        Type tokens = form.GetType().Assembly.GetType("SeccFirmwarePackager.UiColors", true);
        Color cardColor = SkinColor(tokens, "Card");
        Color fieldColor = Find(form, "Path_PFC").BackColor;
        Assert(canvas.ToArgb() == SkinColor(tokens, "Canvas").ToArgb() && fieldColor.ToArgb() == SkinColor(tokens, "Field").ToArgb(),
            "actual canvas and field use silver skin tokens");
        Assert(Luminance(cardColor) > Luminance(fieldColor) && Luminance(fieldColor) > Luminance(canvas),
            "silver card, field and canvas retain distinct lightness layers");
        foreach (Color surface in new[] { canvas, cardColor, fieldColor })
            Assert(Math.Max(surface.R, Math.Max(surface.G, surface.B)) - Math.Min(surface.R, Math.Min(surface.G, surface.B)) <= 16,
                "silver surfaces remain low-chroma neutrals");
        Assert(card.Controls[0].BackColor.A == 0, "card inner layout preserves parent gradient instead of opaque flat fill");
        foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
        {
            TextBox path = (TextBox)Find(form, "Path_" + type);
            Control hint = Find(form, "DragHint_" + type);
            Assert(path.Text == "" && path.ReadOnly && path.AllowDrop, "empty path retains selection behavior " + type);
            Assert(hint != null && hint.Visible && hint.AllowDrop && hint.Parent == path.Parent &&
                hint.Text == "拖入固件或粘贴路径", "visible drag prompt accepts drops " + type);
            Assert(hint.Width >= 80 && hint.Height >= hint.Font.Height &&
                hint.Parent.GetChildAtPoint(new Point(hint.Left + hint.Width / 2, hint.Top + hint.Height / 2)) == hint,
                "drag prompt is visible above the input " + type + " hint=" + hint.Bounds + " input=" + path.Bounds);
        }
        CheckCompactLayout(form);
        Size original = form.Size;
        try { form.Size = form.MinimumSize; form.PerformLayout(); Application.DoEvents(); CheckCompactLayout(form); }
        finally { form.Size = original; form.PerformLayout(); Application.DoEvents(); }
    }
    private static void TestFilenameWorkflow(Form form, string work)
    {
        Type t = form.GetType();
        MethodInfo load = t.GetMethod("LoadFolder", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo clear = t.GetMethod("ClearAllInputs", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo setFile = t.GetMethod("SetInputFile", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(load != null && clear != null && setFile != null, "filename workflow methods exist");
        clear.Invoke(form, null);
        string folder = Path.Combine(work, "batch-fixtures"); Directory.CreateDirectory(folder);
        string pfc = Path.Combine(folder, "pfc_board_v23_release.BIN");
        File.WriteAllBytes(pfc, new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, "M4_V4.hex"), new byte[] { 1 });
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        File.WriteAllBytes(Path.Combine(folder, "nested", "PLC_V9.bin"), new byte[] { 1 });
        load.Invoke(form, new object[] { folder });
        Assert(Find(form, "Path_PFC").Text == pfc && Find(form, "Name_PFC").Text == "pfc_board_v23_release" && Find(form, "Version_PFC").Text == "v23", "batch recognizes stem and preserves version case");
        Assert(!Find(form, "DragHint_PFC").Visible, "selected file replaces drag prompt");
        Assert(Find(form, "Path_M4").Text == "" && Find(form, "Path_PLC").Text == "", "batch ignores wrong extension and nested files");
        File.WriteAllBytes(Path.Combine(folder, "PFC_other_V99.bin"), new byte[] { 1 });
        Find(form, "Path_LLC").Text = pfc; Find(form, "Name_LLC").Text = "old LLC"; Find(form, "Version_LLC").Text = "Vold";
        File.WriteAllBytes(Path.Combine(folder, "LLC_withoutversion.bin"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, "PLC_" + new string('a', 98) + "_V1.bin"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, "ESP32_" + "V" + new string('a', 64) + ".bin"), new byte[] { 1 });
        load.Invoke(form, new object[] { folder });
        Assert(Find(form, "Path_PFC").Text == pfc && Find(form, "Version_PFC").Text == "v23", "duplicate type preserves prior selection");
        Assert(Find(form, "Path_LLC").Text == pfc && Find(form, "Name_LLC").Text == "old LLC" && Find(form, "Version_LLC").Text == "Vold", "missing version preserves prior selection");
        Assert(Find(form, "Path_PLC").Text == "" && Find(form, "Path_ESP32").Text == "", "oversize metadata skipped without truncation");
        Assert(!String.IsNullOrWhiteSpace(Find(form, "ResultDetails").Text), "batch decisions have a visible log");
        object m4Row = null;
        foreach (object row in (System.Collections.IEnumerable)t.GetField("rows", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form))
            if (row.GetType().GetField("Type").GetValue(row).ToString() == "M4") m4Row = row;
        string manual = Path.Combine(work, "M4_board_V7.8_debug.bin"); File.WriteAllBytes(manual, new byte[] { 2 });
        setFile.Invoke(form, new object[] { m4Row, manual });
        Assert(Find(form, "Name_M4").Text == "M4_board_V7.8_debug" && Find(form, "Version_M4").Text == "V7", "manual selection extracts metadata");
        string noVersion = Path.Combine(work, "M4_manual.bin"); File.WriteAllBytes(noVersion, new byte[] { 3 });
        setFile.Invoke(form, new object[] { m4Row, noVersion });
        Assert(Find(form, "Name_M4").Text == "M4_manual" && Find(form, "Version_M4").Text == "", "manual missing version remains empty, no stale version");
        string limitsFolder = Path.Combine(work, "limits-fixtures"); Directory.CreateDirectory(limitsFolder);
        string extrasFolder = Path.Combine(work, "limits-extra"); Directory.CreateDirectory(extrasFolder);
        string[] kinds = { "PFC", "LLC", "M4", "PLC", "ESP32" };
        int[] limits = { 256000, 256000, 524288, 2097152, 2621440 };
        System.Collections.IEnumerable allRows = (System.Collections.IEnumerable)t.GetField("rows", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
        int k = 0;
        foreach (object row in allRows)
        {
            if (row.GetType().GetField("Type").GetValue(row).ToString() == "SecureChip") continue;
            string bound = Path.Combine(limitsFolder, kinds[k] + "_V1.bin");
            File.WriteAllBytes(bound, new byte[limits[k]]);
            setFile.Invoke(form, new object[] { row, bound });
            Assert(Find(form, "Path_" + kinds[k]).Text == bound, "manual exact limit accepted " + kinds[k]);
            string oldName = Find(form, "Name_" + kinds[k]).Text;
            string emptyFile = Path.Combine(extrasFolder, kinds[k] + "_empty.bin");
            File.WriteAllBytes(emptyFile, new byte[0]);
            bool rejected = false;
            try { setFile.Invoke(form, new object[] { row, emptyFile }); }
            catch (TargetInvocationException ex) { if (!(ex.InnerException is InvalidDataException)) throw; rejected = true; }
            Assert(rejected && Find(form, "Name_" + kinds[k]).Text == oldName, "empty input preserves previous selection " + kinds[k]);
            string overFile = Path.Combine(extrasFolder, kinds[k] + "_V2.bin");
            File.WriteAllBytes(overFile, new byte[limits[k] + 1]);
            int beforeManual = Find(form, "ResultDetails").Text.Length;
            rejected = false;
            try { setFile.Invoke(form, new object[] { row, overFile }); }
            catch (TargetInvocationException ex) { if (!(ex.InnerException is InvalidDataException)) throw; rejected = true; }
            if (k < 4)
                Assert(!rejected && Find(form, "Path_" + kinds[k]).Text == overFile &&
                       Find(form, "ResultDetails").Text.Substring(beforeManual).Contains(kinds[k] + " 固件实际大小") &&
                       Find(form, "ResultDetails").Text.Substring(beforeManual).Contains("超过预算"),
                       "over-budget input accepted and warned " + kinds[k]);
            else
                Assert(rejected && Find(form, "Path_" + kinds[k]).Text == bound, "ESP32 hard limit preserves previous selection");
            k++;
        }
        string safeEsp = Path.Combine(extrasFolder, "ESP32_safe_V1.bin");
        File.WriteAllBytes(safeEsp, new byte[limits[4]]);
        object espRow = null;
        foreach (object row in allRows)
            if (row.GetType().GetField("Type").GetValue(row).ToString() == "ESP32") espRow = row;
        setFile.Invoke(form, new object[] { espRow, safeEsp });
        for (k = 0; k < kinds.Length; k++)
            File.WriteAllBytes(Path.Combine(limitsFolder, kinds[k] + "_V1.bin"), new byte[limits[k] + 1]);
        int beforeBatch = Find(form, "ResultDetails").Text.Length;
        load.Invoke(form, new object[] { limitsFolder });
        for (k = 0; k < 4; k++)
            Assert(Find(form, "Path_" + kinds[k]).Text == Path.Combine(limitsFolder, kinds[k] + "_V1.bin"), "over-budget batch loads " + kinds[k]);
        Assert(Find(form, "Path_ESP32").Text == safeEsp, "oversized ESP32 batch preserves old selection");
        string batchResults = Find(form, "ResultDetails").Text.Substring(beforeBatch);
        Assert(batchResults.Contains("ESP32") && batchResults.Contains("上限"), "ESP32 rejection reported");
        foreach (string kind in new[] { "PFC", "LLC", "M4", "PLC" })
            Assert(batchResults.Contains(kind + " 固件实际大小") && batchResults.Contains("超过预算"),
                   "one-click load reports budget warning " + kind);
        ((Button)Find(form, "ClearAllButton")).PerformClick();
        foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
            foreach (string prefix in new[] { "Path_", "Name_", "Version_" })
                Assert(Find(form, prefix + type).Text == "", "clear all resets " + prefix + type);
        foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
            Assert(Find(form, "DragHint_" + type).Visible, "drag prompt returns after clear " + type);
        Assert(((DataGridView)Find(form, "PreviewGrid")).Rows.Count == 0, "clear all removes preview rows");
        Assert(File.Exists(pfc) && File.Exists(manual) && File.Exists(noVersion), "clear all does not delete files");
    }
    private static void TestSecureChipFirmwareWorkflow(Form form, string work)
    {
        Control m4 = Find(form, "FirmwareCard_M4");
        Control secure = Find(form, "FirmwareCard_SecureChip");
        Control plc = Find(form, "FirmwareCard_PLC");
        Assert(secure != null && m4.Top < secure.Top && secure.Top < plc.Top,
            "Secure Chip card is between M4 and PLC");
        Control secureLabel = Find(secure, "FirmwareType_SecureChip");
        Assert(secureLabel.Text == "Secure\r\nChip" && secureLabel.AccessibleName == "Secure Chip",
            "Secure Chip is set on two lines");
        int pathLeft = Find(secure, "Path_SecureChip").PointToScreen(Point.Empty).X;
        foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
            Assert(Find(form, "Path_" + type).PointToScreen(Point.Empty).X == pathLeft,
                "Secure Chip drop field aligns with " + type);
        string folder = Path.Combine(work, "secure-fixtures"); Directory.CreateDirectory(folder);
        string input = Path.Combine(folder, "secure_board_v12.3_debug.BIN");
        File.WriteAllBytes(input, new byte[] { 6, 0xbb, 0xcc });
        Find(form, "FolderPath").Text = folder;
        ((Button)Find(form, "AutoLoadButton")).PerformClick();
        Assert(Find(form, "Path_SecureChip").Text == input &&
               Find(form, "Name_SecureChip").Text == "secure_board_v12.3_debug" &&
               Find(form, "Version_SecureChip").Text == "v12", "Secure Chip one-click load and M4 filename version rule");
        string output = Path.Combine(work, "secure-ui-package.bin");
        Find(form, "OutputPath").Text = output;
        ((Button)Find(form, "BuildButton")).PerformClick();
        byte[] package = File.ReadAllBytes(output);
        Assert(BitConverter.ToUInt16(package, 0x10) == 1 && BitConverter.ToUInt16(package, 0x28) == 6,
            "Secure Chip row generates a Type 6 V2 package");
        ((Button)Find(form, "ClearAllButton")).PerformClick();
    }

    private static void TestPlcFirmwareWorkflow(Form form, string work)
    {
        Type t = form.GetType();
        MethodInfo load = t.GetMethod("LoadFolder", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo setFile = t.GetMethod("SetInputFile", BindingFlags.Instance | BindingFlags.NonPublic);
        object plcRow = null, pfcRow = null;
        foreach (object row in (System.Collections.IEnumerable)t.GetField("rows", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form))
        {
            string type = row.GetType().GetField("Type").GetValue(row).ToString();
            if (type == "PLC") plcRow = row;
            if (type == "PFC") pfcRow = row;
        }
        Assert(plcRow != null && pfcRow != null, "PLC and PFC rows exist");
        string folder = Path.Combine(work, "plc-simage-fixtures"); Directory.CreateDirectory(folder);
        string plc = Path.Combine(folder, "PLC_maya-2.6.7.10.simage");
        string pfc = Path.Combine(folder, "PFC_maya-2.6.7.10.simage");
        byte[] payload = new byte[8193];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 19 + 7) & 255);
        File.WriteAllBytes(plc, payload); File.WriteAllBytes(pfc, new byte[] { 9, 8, 7 });
        load.Invoke(form, new object[] { folder });
        Assert(Find(form, "Path_PLC").Text == plc, "one-click loads PLC .simage");
        Assert(Find(form, "Name_PLC").Text == "PLC_maya-2.6.7.10" && Find(form, "Version_PLC").Text == "maya-2.6.7.10", "PLC name and full maya version are parsed");
        Assert(Find(form, "Path_PFC").Text == "", "one-click ignores non-BIN PFC");

        string output = Path.Combine(work, "plc-simage-package.bin");
        Find(form, "OutputPath").Text = output;
        ((Button)Find(form, "BuildButton")).PerformClick(); Application.DoEvents();
        Assert(File.Exists(output) && Find(form, "HeaderViewButton").Enabled, "PLC .simage generates a verified joint BIN");
        byte[] bundle = File.ReadAllBytes(output);
        int directory = 0x28;
        int nameLength = BitConverter.ToUInt16(bundle, directory + 2);
        int versionLength = BitConverter.ToUInt16(bundle, directory + 0x1C);
        int dataOffset = (int)BitConverter.ToUInt32(bundle, directory + 4);
        int dataSize = (int)BitConverter.ToUInt32(bundle, directory + 8);
        Assert(BitConverter.ToUInt16(bundle, 0x10) == 1 && BitConverter.ToUInt16(bundle, directory) == 4,
            "joint BIN contains one PLC directory entry");
        Assert(Encoding.UTF8.GetString(bundle, directory + 0x1E, nameLength) == "PLC_maya-2.6.7.10" &&
            Encoding.UTF8.GetString(bundle, directory + 0x46, versionLength) == "maya-2.6.7.10",
            "joint BIN stores the exact PLC name and version");
        bool samePayload = dataSize == payload.Length;
        for (int i = 0; samePayload && i < payload.Length; i++) samePayload = bundle[dataOffset + i] == payload[i];
        Assert(samePayload, "PLC firmware bytes are unchanged inside the joint BIN");
        byte[] digest;
        using (MD5 md5 = MD5.Create()) digest = md5.ComputeHash(payload);
        bool sameMd5 = true;
        for (int i = 0; i < digest.Length; i++) if (bundle[directory + 12 + i] != digest[i]) sameMd5 = false;
        Assert(sameMd5, "PLC directory MD5 covers the original .simage bytes");
        Assert(Find(form, "FtpFilePath").Text == output, "PLC package is passed to FTP");

        string existingName = Find(form, "Name_PLC").Text;
        bool rejected = false;
        try { setFile.Invoke(form, new object[] { plcRow, pfc }); }
        catch (TargetInvocationException ex) { if (!(ex.InnerException is InvalidDataException)) throw; rejected = true; }
        Assert(rejected && Find(form, "Path_PLC").Text == plc && Find(form, "Name_PLC").Text == existingName,
            "wrong type in PLC is rejected and previous selection preserved");
        rejected = false;
        try { setFile.Invoke(form, new object[] { pfcRow, pfc }); }
        catch (TargetInvocationException ex) { if (!(ex.InnerException is InvalidDataException)) throw; rejected = true; }
        Assert(rejected && Find(form, "Path_PFC").Text == "", "manual non-BIN PFC remains rejected");

        string duplicate = Path.Combine(folder, "PLC_maya-2.6.7.11.other");
        File.WriteAllBytes(duplicate, new byte[] { 3 });
        string before = Find(form, "ResultDetails").Text;
        load.Invoke(form, new object[] { folder });
        Assert(Find(form, "Path_PLC").Text == plc && Find(form, "ResultDetails").Text.Substring(before.Length).Contains("2 个同类文件"),
            "multiple PLC suffixes do not silently choose a file");

        string original = Path.Combine(work, "maya-2.6.7.10.simage");
        File.WriteAllBytes(original, new byte[] { 6, 7 });
        setFile.Invoke(form, new object[] { plcRow, original });
        Assert(Find(form, "Name_PLC").Text == "maya-2.6.7.10" && Find(form, "Version_PLC").Text == "maya-2.6.7.10", "manual PLC also accepts original maya filename");
        string empty = Path.Combine(work, "PLC_maya-2.6.7.12.simage");
        File.WriteAllBytes(empty, new byte[0]);
        rejected = false;
        try { setFile.Invoke(form, new object[] { plcRow, empty }); }
        catch (TargetInvocationException ex) { if (!(ex.InnerException is InvalidDataException)) throw; rejected = true; }
        Assert(rejected && Find(form, "Path_PLC").Text == original, "empty PLC .simage retains previous selection");
        string noSuffixFolder = Path.Combine(work, "plc-no-suffix-fixtures"); Directory.CreateDirectory(noSuffixFolder);
        string noSuffix = Path.Combine(noSuffixFolder, "PLC_maya-2.6.7.10");
        File.WriteAllBytes(noSuffix, new byte[] { 1, 2 });
        load.Invoke(form, new object[] { noSuffixFolder });
        Assert(Find(form, "Path_PLC").Text == noSuffix && Find(form, "Name_PLC").Text == "PLC_maya-2.6.7.10" &&
            Find(form, "Version_PLC").Text == "maya-2.6.7.10", "extensionless PLC keeps the final numeric version segment");
        ((Button)Find(form, "ClearAllButton")).PerformClick();
    }

    private static void TestHelpDialog(Form owner, string work)
    {
        Rectangle oldBounds = owner.Bounds;
        string oldOutput = Find(owner, "OutputPath").Text;
        string oldResult = Find(owner, "ResultDetails").Text;
        Exception failure = null; bool inspected = false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        using (Timer timer = new Timer())
        {
            timer.Interval = 150;
            timer.Tick += delegate
            {
                Form help = null;
                foreach (Form open in Application.OpenForms) if (open.Text == "操作说明") { help = open; break; }
                if (help == null)
                {
                    if (DateTime.UtcNow < deadline) return;
                    timer.Stop(); failure = new Exception("Help dialog not found within five seconds");
                    Form unexpectedModal = null;
                    foreach (Form open in Application.OpenForms) if (open != owner && open.Modal) { unexpectedModal = open; break; }
                    if (unexpectedModal != null) unexpectedModal.Close();
                    return;
                }
                timer.Stop();
                try
                {
                    TextBox text = (TextBox)Find(help, "HelpText");
                    Assert(help.Modal && text != null && text.ReadOnly, "help is modal and read-only");
                    foreach (string term in new[] { "39", "预算", "256,000", "524,288", "2,097,152", "2,621,440", "6,291,456", "4096", "0x0FFF", "FTP", "明文", "一键清理" })
                        Assert(text.Text.Contains(term), "help contains " + term);
                    File.WriteAllText(Path.Combine(work, "help-text.txt"), text.Text);
                    using (Bitmap image = new Bitmap(help.Width, help.Height))
                    { help.DrawToBitmap(image, new Rectangle(Point.Empty, help.Size)); image.Save(Path.Combine(work, "help-dialog.png")); }
                    inspected = true;
                }
                catch (Exception ex) { failure = ex; }
                finally { help.Close(); }
            };
            timer.Start();
            ((Button)Find(owner, "HelpButton")).PerformClick();
            timer.Stop();
        }
        if (failure != null) throw failure;
        Assert(inspected, "help dialog inspected before close");
        Assert(owner.Bounds == oldBounds && Find(owner, "OutputPath").Text == oldOutput && Find(owner, "ResultDetails").Text == oldResult,
            "closing help preserves window bounds and state");
    }
    private static void TestHeaderDialog(Form owner)
    {
        Exception failure = null; bool inspected = false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        using (Timer timer = new Timer())
        {
            timer.Interval = 100;
            timer.Tick += delegate
            {
                Form viewer = null;
                foreach (Form open in Application.OpenForms) if (open.Name == "HeaderViewer") { viewer = open; break; }
                if (viewer == null)
                {
                    if (DateTime.UtcNow < deadline) return;
                    timer.Stop(); failure = new Exception("Header dialog not found within five seconds");
                    foreach (Form open in Application.OpenForms)
                        if (open != owner && open.Modal) { open.Close(); break; }
                    return;
                }
                timer.Stop();
                try
                {
                    RichTextBox hex = (RichTextBox)Find(viewer, "HeaderHex");
                    Assert(viewer.Text == "", "header viewer has no title text");
                    Assert(viewer.Modal && hex != null && hex.ReadOnly && hex.Lines.Length == 256, "header button opens read-only full header");
                    int glyph = TextRenderer.MeasureText("|", hex.Font, Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
                    int right = hex.GetPositionFromCharIndex(hex.Lines[0].Length - 1).X + glyph;
                    Assert(right <= hex.ClientSize.Width && hex.ClientSize.Width - right <= Math.Max(32, hex.Font.Height * 2),
                        "opened header dialog shows full row without excess right margin");
                    inspected = true;
                }
                catch (Exception ex) { failure = ex; }
                finally { viewer.Close(); }
            };
            timer.Start();
            ((Button)Find(owner, "HeaderViewButton")).PerformClick();
            timer.Stop();
        }
        if (failure != null) throw failure;
        Assert(inspected, "header dialog inspected before close");
    }
    private static void CheckPageSwitch(Form form, string tab, Control outgoing, Control incoming)
    {
        Rectangle bounds = form.Bounds;
        Rectangle restoreBounds = form.RestoreBounds;
        FormWindowState state = form.WindowState;
        Size minimum = form.MinimumSize;
        int windowBoundsChanges = 0;
        int visibleOutgoingResizes = 0;
        EventHandler windowChange = delegate { windowBoundsChanges++; };
        EventHandler outgoingResize = delegate { if (outgoing.Visible) visibleOutgoingResizes++; };
        form.LocationChanged += windowChange;
        form.Resize += windowChange;
        outgoing.Resize += outgoingResize;
        try
        {
            ((Button)Find(form, tab)).PerformClick(); Application.DoEvents();
            Assert(incoming.Visible && !outgoing.Visible, tab + " displays the selected page");
            Assert(visibleOutgoingResizes == 0, tab + " does not resize the outgoing page while it is visible");
            Assert(form.Bounds == bounds && form.RestoreBounds == restoreBounds && form.WindowState == state &&
                form.MinimumSize == minimum && windowBoundsChanges == 0,
                tab + " keeps window position, bounds, state and minimum size: " + bounds + " -> " + form.Bounds);
        }
        finally
        {
            outgoing.Resize -= outgoingResize;
            form.Resize -= windowChange;
            form.LocationChanged -= windowChange;
        }
    }

    private static void TestNavigationLayout(Form form)
    {
        Control pack = Find(form, "ContentScroll");
        Control upgrade = Find(form, "UpgradeScroll");
        Rectangle startupBounds = form.Bounds;
        Rectangle adjustedBounds = new Rectangle(startupBounds.X + 24, startupBounds.Y + 12,
            startupBounds.Width + 60, startupBounds.Height + 72);
        try
        {
            CheckPageSwitch(form, "UpgradePageTab", pack, upgrade);
            CheckPageSwitch(form, "PackPageTab", upgrade, pack);
            form.Bounds = adjustedBounds; Application.DoEvents();
            Assert(form.Size != startupBounds.Size && form.WindowState == FormWindowState.Normal,
                "the normal window size was adjusted before switching pages");
            CheckPageSwitch(form, "UpgradePageTab", pack, upgrade);
            CheckPageSwitch(form, "PackPageTab", upgrade, pack);
            form.WindowState = FormWindowState.Maximized; Application.DoEvents();
            Assert(form.WindowState == FormWindowState.Maximized, "the window was maximized before switching pages");
            CheckPageSwitch(form, "UpgradePageTab", pack, upgrade);
            CheckPageSwitch(form, "PackPageTab", upgrade, pack);
            form.WindowState = FormWindowState.Normal; Application.DoEvents();
            Assert(form.WindowState == FormWindowState.Normal, "the window was restored before switching pages");
            CheckPageSwitch(form, "UpgradePageTab", pack, upgrade);
            CheckPageSwitch(form, "PackPageTab", upgrade, pack);
            Console.WriteLine("PASS default, adjusted, maximized and restored window bounds stay fixed in both directions");
        }
        finally
        {
            form.WindowState = FormWindowState.Normal;
            form.Bounds = startupBounds;
        }
    }

    private static void CheckDirectLocalUpgrade(Form form)
    {
        Control page = Find(form, "UpgradePage");
        foreach (string name in new[] { "UpgradeModes", "LocalUpgradeMode", "RemoteUpgradeMode", "RemoteUpgradeSettings",
            "RemotePlatformAddress", "RemoteCpid", "RemoteAccount", "RemotePassword" })
            Assert(page.Controls.Find(name, true).Length == 0, "the local upgrade page has no mode selector or platform form: " + name);

        foreach (string name in new[] { "LocalDeviceIp", "LocalDevicePort", "UpgradeTimeoutSettings",
            "UpgradeBrowsePackage", "ConfigureMaintenanceIpButton" })
        {
            Control control = Find(page, name);
            Assert(control.Visible && control.Enabled &&
                page.RectangleToScreen(page.ClientRectangle).Contains(control.RectangleToScreen(control.ClientRectangle)),
                "entering device upgrade directly exposes " + name);
        }
        Control settings = Find(page, "UpgradeSettingsCard");
        Control ip = Find(page, "LocalDeviceIp");
        Control port = Find(page, "LocalDevicePort");
        Point ipPosition = ip.PointToScreen(Point.Empty);
        Point portPosition = port.PointToScreen(Point.Empty);
        Assert(ipPosition.X == portPosition.X && ipPosition.Y < portPosition.Y, "IP and port stack on the same left edge");
        Control configure = Find(page, "ConfigureMaintenanceIpButton");
        Control restore = Find(page, "RestoreMaintenanceIpButton");
        Control timeout = Find(page, "UpgradeTimeoutSettings");
        Point configurePosition = configure.PointToScreen(Point.Empty);
        Point restorePosition = restore.PointToScreen(Point.Empty);
        Point timeoutPosition = timeout.PointToScreen(Point.Empty);
        Assert(configurePosition.X > ipPosition.X + ip.Width && configurePosition.X == restorePosition.X &&
            configurePosition.X == timeoutPosition.X && configurePosition.Y < restorePosition.Y &&
            restorePosition.Y < timeoutPosition.Y && configure.Size == restore.Size && configure.Size == timeout.Size,
            "network actions form one equally sized column on the right");
        using (Graphics graphics = form.CreateGraphics())
            Assert(ip.PointToScreen(Point.Empty).Y - settings.PointToScreen(Point.Empty).Y <= 24 * graphics.DpiY / 96,
                "device connection settings start at the top of the card with no mode row");
        Console.WriteLine("PASS device upgrade opens editable local connection settings and actions without a mode selector");
    }

    private static void TestUpgradePage(Form form, string work, string package)
    {
        Size packageWindow = form.Size;
        string oldOutput = Find(form, "OutputPath").Text;
        string oldFtpFile = Find(form, "FtpFilePath").Text;
        Control page = Find(form, "UpgradePage");
        TextBox file = (TextBox)Find(form, "UpgradePackagePath");
        TextBox log = (TextBox)Find(form, "UpgradeOperationLog");
        Assert(!page.Visible && Find(form, "ContentScroll").Visible, "packaging page is initially selected");
        Assert(file.Text == package, "generated package is automatically associated without reselection");
        Assert(log.Text.Contains("已关联新生成的升级文件：" + Path.GetFileName(package)) && log.Text.Contains("目标版本：M4 V000B01D15"),
            "generated package and firmware version appear in the upgrade log");
        ((Button)Find(form, "UpgradePageTab")).PerformClick(); Application.DoEvents();
        Assert(page.Visible && !Find(form, "ContentScroll").Visible, "upgrade tab displays its page");
        Assert(Find(form, "HelpButton").Visible && Find(form, "UpgradePageTab").Font.Bold && !Find(form, "PackPageTab").Font.Bold,
            "help remains visible and selected-page emphasis switches");
        Rectangle nav = Find(form, "UpgradePageTab").RectangleToScreen(Find(form, "UpgradePageTab").ClientRectangle);
        Rectangle card = Find(form, "UpgradePackageCard").RectangleToScreen(Find(form, "UpgradePackageCard").ClientRectangle);
        Assert(card.Top >= nav.Bottom && card.Top - nav.Bottom <= 12, "upgrade content sits close to the navigation");
        Control browse = Find(form, "UpgradeBrowsePackage");
        Assert(Find(form, "UpgradePackageInfo") == null && browse.PointToScreen(Point.Empty).X > file.PointToScreen(Point.Empty).X + file.Width
            && card.Height < 3 * browse.Height + 12, "package card contains one file row and no version preview");
        Assert(form.Size == packageWindow, "upgrade page keeps the packaging window size");
        CheckDirectLocalUpgrade(form);
        Assert(Find(form, "StartUpgradeButton").Enabled && Find(form, "UpgradeStatus").Text.Contains("准备本地升级"),
            "a valid package enables the local upgrade action");
        Assert(Find(form, "StopUpgradeButton") == null && Find(form, "StopUpgradeHint") == null,
            "the stop placeholder and protocol notice are absent");
        Control readVersions = Find(form, "ReadFirmwareVersionsButton");
        Control localStart = Find(form, "StartUpgradeButton");
        Assert(localStart.Parent == readVersions.Parent && localStart.Top == readVersions.Top &&
            readVersions.Left >= localStart.Right && readVersions.Left - localStart.Right <= 12,
            "local start and read versions are immediate horizontal neighbors");
        Size mainActionSize = Find(form, "BuildButton").Size;
        Assert(localStart.Size == mainActionSize && readVersions.Size == mainActionSize,
            "local start and read versions share main button size: " + localStart.Size + " / " + readVersions.Size + " vs " + mainActionSize);
        Assert(!Find(form, "UpgradeTransferPercent").Visible, "transfer percentage is hidden until the device accepts an upgrade");
        Control stages = Find(form, "UpgradeStages");
        Rectangle progressBand = stages.RectangleToScreen(stages.ClientRectangle);
        Control resultCard = Find(form, "UpgradeResultCard");
        Rectangle progressCard = resultCard.RectangleToScreen(resultCard.ClientRectangle);
        Rectangle readButtonBounds = readVersions.RectangleToScreen(readVersions.ClientRectangle);
        Assert(localStart.PointToScreen(Point.Empty).Y >= progressBand.Bottom && progressCard.Right - readButtonBounds.Right < 25,
            "start and read versions sit at the bottom right below the progress stages");
        string[] stageTitles = { "包检验", "连接成功", "文件传输", "MD5校验", "安装完成", "版本核对" };
        int stageHeight;
        using (Graphics graphics = form.CreateGraphics()) stageHeight = (int)Math.Round(16 * graphics.DpiY / 96);
        int previousLineEnd = progressBand.Left;
        for (int i = 0; i < stageTitles.Length; ++i)
        {
            Control step = Find(stages, "UpgradeStage" + (i + 1));
            Control line = Find(stages, "UpgradeStageLine" + (i + 1));
            Rectangle stepBounds = step.RectangleToScreen(step.ClientRectangle);
            Rectangle lineBounds = line.RectangleToScreen(line.ClientRectangle);
            Assert(line.Visible && progressBand.Contains(lineBounds) && lineBounds.Left >= previousLineEnd &&
                lineBounds.Width > 0 && lineBounds.Height == stageHeight && lineBounds.Bottom <= stepBounds.Top,
                "upgrade stage line is separate and above the title: " + stageTitles[i]);
            Size preferred = step.PreferredSize;
            int lineCenter = lineBounds.Left + lineBounds.Width / 2;
            Assert(step.Visible && step.Text == stageTitles[i] && progressBand.Contains(stepBounds) &&
                stepBounds.Left <= lineCenter && stepBounds.Right > lineCenter &&
                preferred.Width <= step.Width && preferred.Height <= step.Height, "upgrade stage title fits: " + step.Text);
            previousLineEnd = lineBounds.Right;
        }
        Assert(readVersions.Visible && readVersions.Enabled && readVersions.Text == "读取版本",
            "local read-only version control is available independently of start");
        Assert(file.ReadOnly && file.AllowDrop && Find(form, "UpgradePackageHint").AllowDrop, "upgrade BIN supports safe drag and selection");
        TextBox localIp = (TextBox)Find(form, "LocalDeviceIp");
        TextBox localPort = (TextBox)Find(form, "LocalDevicePort");
        Assert(localIp.Text == "192.168.198.50" && localPort.Text == "8090", "local device defaults are populated");
        localIp.Text = "192.0.2.10"; localPort.Text = "12345";
        MethodInfo select = page.GetType().GetMethod("SelectPackage", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(select != null, "upgrade package selection exists");
        string alternate = Path.Combine(work, "alternate-upgrade.bin");
        File.Copy(package, alternate, true);
        byte[] before = File.ReadAllBytes(alternate);
        int logStart = log.TextLength;
        select.Invoke(page, new object[] { alternate });
        WaitFor(delegate { return log.Text.IndexOf("已选择升级文件：" + Path.GetFileName(alternate), logStart, StringComparison.Ordinal) >= 0; },
            "alternate package validation completes");
        Assert(file.Text == alternate && log.Text.Substring(logStart).Contains("目标版本：M4 V000B01D15"),
            "manual selection replaces generated package and adds its version to the log");
        Assert(Convert.ToBase64String(File.ReadAllBytes(alternate)) == Convert.ToBase64String(before), "selection does not modify or upload the package");
        string other = Path.Combine(work, "ordinary.txt");
        logStart = log.TextLength;
        select.Invoke(page, new object[] { other }); Application.DoEvents();
        Assert(file.Text == alternate && log.Text.Substring(logStart).Contains("请选择一个存在的 BIN 文件"),
            "non-BIN selection keeps previous file and logs the reason");
        string unknown = Path.Combine(work, "unknown.bin"); File.WriteAllBytes(unknown, new byte[] { 1, 2, 3 });
        logStart = log.TextLength;
        select.Invoke(page, new object[] { unknown });
        WaitFor(delegate { return log.Text.IndexOf("无法识别", logStart, StringComparison.Ordinal) >= 0; },
            "invalid package validation completes");
        Assert(file.Text == unknown && !localStart.Enabled, "unknown BIN can be selected without claiming validity");
        Assert(log.Text.Substring(logStart).Contains("不足 4 KiB"), "truncated upgrade bundle logs the validation reason");
        logStart = log.TextLength;
        select.Invoke(page, new object[] { package });
        WaitFor(delegate { return log.Text.IndexOf("目标版本：M4 V000B01D15", logStart, StringComparison.Ordinal) >= 0; },
            "valid package validation completes");
        Assert(file.Text == package && localStart.Enabled, "valid package can be selected again");

        foreach (string name in new[] { "PackPageTab", "UpgradePageTab", "StartUpgradeButton" })
        {
            Control c = Find(form, name);
            Size caption = TextRenderer.MeasureText(c.Text, c.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            Assert(c.ClientSize.Width >= caption.Width + 12 && c.ClientSize.Height >= caption.Height + 4, "upgrade caption fits " + name);
        }
        form.Size = form.MinimumSize; form.PerformLayout(); Application.DoEvents();
        Size adjustedWindow = form.Size;
        Panel scroll = (Panel)Find(form, "UpgradeScroll");
        Control start = Find(form, "StartUpgradeButton");
        scroll.ScrollControlIntoView(start); Application.DoEvents();
        Assert(scroll.RectangleToScreen(scroll.ClientRectangle).Contains(start.RectangleToScreen(start.ClientRectangle)), "upgrade action is reachable at minimum size");
        Assert(log.ClientSize.Height >= log.Font.Height * 8, "the minimum window leaves room for eight log lines");
        using (Bitmap image = new Bitmap(form.Width, form.Height))
        { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(work, "upgrade-local-render.png")); }
        ((Button)Find(form, "PackPageTab")).PerformClick(); Application.DoEvents();
        Assert(form.Size == adjustedWindow && Find(form, "ContentScroll").Visible && !page.Visible, "packaging page keeps the window size set on the upgrade page");
        Assert(Find(form, "OutputPath").Text == oldOutput && Find(form, "FtpFilePath").Text == oldFtpFile, "page switching retains packaging and FTP choices");
        ((Button)Find(form, "UpgradePageTab")).PerformClick(); Application.DoEvents();
        Assert(page.Visible && file.Text == package && localIp.Text == "192.0.2.10" && localPort.Text == "12345",
            "upgrade page retains the selected package and connection settings");
        ((Button)Find(form, "PackPageTab")).PerformClick(); Application.DoEvents();
        form.Size = packageWindow;
    }

    private static void TestResultHistory(Assembly app)
    {
        Type formType = app.GetType("SeccFirmwarePackager.MainForm");
        using (Form form = (Form)Activator.CreateInstance(formType, true))
        {
            form.Show(); Application.DoEvents();
            RichTextBox log = (RichTextBox)Find(form, "ResultDetails");
            Assert(log.ReadOnly && log.MaxLength == Int32.MaxValue && log.TextLength == 0, "history starts empty and has no small text limit");
            MethodInfo append = formType.GetMethod("AppendResult", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo ftp = formType.GetMethod("ReportFtp", BindingFlags.Instance | BindingFlags.NonPublic);
            DateTime before = DateTime.Now.AddSeconds(-1);
            Color normal = Color.FromArgb(48, 51, 48), red = Color.FromArgb(181, 50, 57);
            append.Invoke(form, new object[] { "正常结果", normal });
            ftp.Invoke(form, new object[] { "相同失败", red });
            ftp.Invoke(form, new object[] { "相同失败", red });
            string initial = log.Text;
            Assert(System.Text.RegularExpressions.Regex.Matches(initial,
                @"(?m)^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] ").Count == 3, "every result has a timestamp");
            DateTime stamp;
            Assert(DateTime.TryParseExact(initial.Substring(1, 19), "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out stamp) && stamp >= before.AddSeconds(-1) && stamp <= DateTime.Now.AddSeconds(1),
                "timestamps use the local current time");
            int first = initial.IndexOf("正常结果", StringComparison.Ordinal);
            int error = initial.IndexOf("相同失败", StringComparison.Ordinal);
            Assert(first >= 0 && error > first && initial.IndexOf("相同失败", error + 1, StringComparison.Ordinal) > error,
                "repeated identical results are retained in order");
            log.Select(first, "正常结果".Length); Assert(log.SelectionColor.ToArgb() == normal.ToArgb(), "normal history retains its color");
            log.Select(error, "相同失败".Length); Assert(log.SelectionColor.ToArgb() == red.ToArgb(), "error history remains red");
            log.Select(log.TextLength, 0);
            ((Button)Find(form, "UpgradePageTab")).PerformClick(); Application.DoEvents();
            ((Button)Find(form, "PackPageTab")).PerformClick(); Application.DoEvents();
            Assert(log.Text == initial, "switching pages does not clear history");
            ((Button)Find(form, "ClearAllButton")).PerformClick(); Application.DoEvents();
            Assert(log.Text.StartsWith(initial, StringComparison.Ordinal) && log.Text.Contains("已清空固件选择"),
                "clearing inputs appends a result instead of clearing history");
            for (int i = 0; i < 500; i++)
                append.Invoke(form, new object[] { "history-" + i + "-" + new string('x', 70), normal });
            Assert(log.TextLength > 32767 && log.Text.Contains("正常结果") && log.Text.Contains("history-499-"),
                "history retains old and new entries beyond 32 KiB");
            form.Close();
        }
        using (Form reopened = (Form)Activator.CreateInstance(formType, true))
        {
            reopened.Show(); Application.DoEvents();
            Assert(((RichTextBox)Find(reopened, "ResultDetails")).TextLength == 0, "closing and reopening starts a fresh session");
            reopened.Close();
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable("SECC_PACKAGER_SETTINGS_DIR", Path.Combine(Path.GetTempPath(), "secc-ui-contract-" + Guid.NewGuid().ToString("N")));
            Application.EnableVisualStyles();
            Assembly app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            Assert(app.GetName().Version.ToString() == "0.0.18.0" &&
                System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.GetFullPath(args[0])).FileVersion == "0.0.18.0",
                "assembly and file version match release");
            foreach (string sound in new[] { "click", "success", "failure" })
                using (Stream stream = app.GetManifestResourceStream("Sounds." + sound + ".wav"))
                    Assert(stream != null && stream.Length > 44, "embedded sound " + sound);
            using (Form form = (Form)Activator.CreateInstance(app.GetType("SeccFirmwarePackager.MainForm"), true))
            {
                form.Show(); Application.DoEvents();
                TestNavigationLayout(form);
                Assert(Find(form, "FtpAddress").Text == "", "FTP address defaults empty");
                Assert(Find(form, "FtpUser").Text == "", "FTP user defaults empty");
                Assert(Find(form, "FtpPassword").Text == "" &&
                    ((TextBox)Find(form, "FtpPassword")).UseSystemPasswordChar, "empty FTP password is masked");
                Assert(form.Text.Contains("V0.0.18"), "tool version separated from format");
                MethodInfo applyAddress = form.GetType().GetMethod("ApplyFtpAddress", BindingFlags.Instance | BindingFlags.NonPublic);
                Find(form, "FtpUser").Text = "synthetic-first";
                Find(form, "FtpPassword").Text = "synthetic-only";
                Assert((bool)applyAddress.Invoke(form, new object[] { "ftp://example.invalid/first/", false }), "first FTP address accepted");
                Assert(Find(form, "FtpUser").Text == "synthetic-first" && Find(form, "FtpPassword").Text == "synthetic-only", "first server keeps newly entered credentials");
                Assert((bool)applyAddress.Invoke(form, new object[] { "ftp://other.invalid/second/", false }), "changed FTP address accepted");
                Assert(Find(form, "FtpUser").Text == "" && Find(form, "FtpPassword").Text == "", "changing server clears previous credentials");
                Find(form, "FtpAddress").Text = "";

                Assert(Find(form, "HelpButton").Size == Find(form, "PackPageTab").Size && Find(form, "HelpButton").Size == Find(form, "UpgradePageTab").Size, "help and page tabs have equal sizes");
                Assert(Find(form, "HelpButton") != null && Find(form, "HelpButton").Visible, "in-content help entry exists");
                Control helpButton = Find(form, "HelpButton");
                Assert(helpButton.Parent.ClientRectangle.Contains(helpButton.Bounds), "help button within parent client bounds");
                Rectangle helpInWindow = form.RectangleToClient(helpButton.RectangleToScreen(helpButton.ClientRectangle));
                Assert(form.ClientRectangle.Contains(helpInWindow), "help button within window viewport");
                Assert(helpButton.ClientSize.Width >= 24 && helpButton.ClientSize.Height >= 20, "help button has usable hit area");
                Assert(Find(form, "HeaderViewButton") != null && !Find(form, "HeaderViewButton").Enabled, "header viewer disabled before generation");
                Assert(Find(form, "FtpToggle") == null && Find(form, "FtpDialog") == null, "no FTP toggle or modal");
                Assert(form.GetType().GetField("ftpDialog", BindingFlags.Instance | BindingFlags.NonPublic) == null, "no private FTP dialog");
                Assert(Find(form, "FtpStatus") == null, "FTP status shares bottom result instead of duplicate label");
                TextBox downloadAddress = (TextBox)Find(form, "FtpDownloadAddress");
                Control copyDownloadAddress = Find(form, "FtpCopyDownloadAddress");
                MethodInfo setDownloadAddress = form.GetType().GetMethod("SetFtpDownloadAddress", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert(downloadAddress != null && downloadAddress.ReadOnly && !downloadAddress.Visible, "download address is hidden until successful upload");
                setDownloadAddress.Invoke(form, new object[] { "ftp://user:synthetic@host/Update/file.bin" });
                Application.DoEvents();
                Assert(downloadAddress.Visible && copyDownloadAddress.Visible && downloadAddress.Text.EndsWith("/Update/file.bin"), "download address and copy action are visible");
                Assert(downloadAddress.Parent.Height == Find(form, "FtpAddress").Parent.Height, "download field height matches FTP inputs");
                Assert(downloadAddress.Parent.Parent.ClientRectangle.Contains(downloadAddress.Parent.Bounds) &&
                    copyDownloadAddress.Parent.ClientRectangle.Contains(copyDownloadAddress.Bounds), "download address controls fit result row");
                setDownloadAddress.Invoke(form, new object[] { null });
                Assert(!downloadAddress.Visible && downloadAddress.Text == "", "clearing download address removes previous link");
                Assert(Find(form, "BrandHeader") == null, "no duplicate banner");
                foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
                    foreach (string prefix in new[] { "Path_", "Name_", "Version_", "Select_", "Clear_" })
                        Assert(Find(form, prefix + type) != null, "retained input " + prefix + type);
                Assert(Find(form, "SoundEnabled") == null, "no sound selector");
                object sounds = form.GetType().GetField("sounds", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                PropertyInfo enabled = sounds.GetType().GetProperty("Enabled");
                Assert((bool)enabled.GetValue(sounds, null), "sound enabled by default");
                enabled.SetValue(sounds, false, null); // Test isolation only; not a user control.
                TestUiRefinement(form);
                Control ftpPanel = Find(form, "FtpInlinePanel");
                Control resultCard = Find(form, "OperationResultCard");
                Assert(ftpPanel != null && ftpPanel.Visible && resultCard != null, "inline FTP and result card visible");
                TableLayoutPanel body = (TableLayoutPanel)resultCard.Parent;
                Assert(body.GetColumnSpan(resultCard) == 2, "operation result spans both columns");
                Label status = (Label)form.GetType().GetField("ftpStatus", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Color red = Color.FromArgb(181, 50, 57);
                form.GetType().GetMethod("ReportFtp", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(form, new object[] { "上传失败：synthetic-test", red });
                RichTextBox resultHistory = (RichTextBox)Find(form, "ResultDetails");
                int failure = resultHistory.Text.LastIndexOf(status.Text, StringComparison.Ordinal);
                Assert(failure >= 0, "FTP error is appended to bottom result");
                resultHistory.Select(failure, status.Text.Length);
                Assert(resultHistory.SelectionColor.ToArgb() == red.ToArgb(), "FTP error retains red text");
                resultHistory.Select(resultHistory.TextLength, 0);
                DataGridView grid = (DataGridView)Find(form, "PreviewGrid");
                Assert(grid.Rows.Count == 0 && !grid.ColumnHeadersVisible, "empty preview has no rows or column headers");
                Assert(Find(form, "PreviewToggle") == null && Find(form, "FtpUsePackage") == null, "removed detail toggle and package shortcut");
                Assert(Find(form, "FtpAddress").Visible, "FTP visible initially");
                Assert(Find(form, "AutoLoadButton").Enabled && Find(form, "FolderPath").Enabled && Find(form, "ClearAllButton").Enabled, "batch loading and clearing enabled");
                foreach (string name in new[] { "AutoLoadButton", "ClearAllButton", "HeaderViewButton", "BuildButton", "FtpDirectoryButton", "FtpUploadButton" })
                    Assert(Find(form, name).Height == 40 && Math.Abs(Find(form, name).Width - Find(form, "AutoLoadButton").Width) <= 1, "uniform primary button " + name + " actual=" + Find(form, name).Size);
                foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
                {
                    Assert(Find(form, "DragHint_" + type).Text == "拖入固件或粘贴路径", "firmware prompt " + type);
                    Assert(Find(form, "Name_" + type).Text == "", "name placeholder not actual input " + type);
                    Assert(Find(form, "Version_" + type).Text == "", "version placeholder not actual input " + type);
                }
                RichTextBox resultBox = (RichTextBox)Find(form, "ResultDetails");
                Assert(resultBox.ClientSize.Height >= resultBox.Font.Height * 10, "results show at least ten text lines");
                {
                    Assert(((TextBox)Find(form, "FtpFilePath")).Text == "", "empty source before generation");
                    Assert(Find(form, "FtpBrowseFile").Visible, "empty source offers file selection");
                    Assert(((TextBox)Find(form, "FtpFilePath")).AllowDrop, "FTP supports file drop");
                    ((TextBox)Find(form, "FtpPassword")).Text = "synthetic-test-only";
                    Assert(((TextBox)Find(form, "FtpPassword")).UseSystemPasswordChar, "password masked");
                }
                {
                    Assert(((TextBox)Find(form, "FtpPassword")).Text == "synthetic-test-only", "inline FTP retains credentials");
                    ((TextBox)Find(form, "FtpPassword")).Clear();
                }
                string work = Path.GetFullPath(args[1]); Directory.CreateDirectory(work);
                TestSilverSkin(app, form, work);
                string input = Path.Combine(work, "contract-input.bin");
                string package = Path.Combine(work, "contract-package-" + Guid.NewGuid().ToString("N") + ".bin");
                string ordinary = Path.Combine(work, "ordinary.txt");
                File.WriteAllBytes(input, TestSupport.WithM4Header(new byte[] { 1, 2, 3, 4 })); File.WriteAllText(ordinary, "synthetic-upload-fixture");
                ((TextBox)Find(form, "Path_M4")).Text = input;
                ((TextBox)Find(form, "Version_M4")).Text = "V000B01D15";
                ((TextBox)Find(form, "OutputPath")).Text = package;
                ((Button)Find(form, "BuildButton")).PerformClick();
                Assert(File.Exists(package), "fixture package generated");
                Assert(Find(form, "HeaderViewButton").Enabled, "successful generation enables header viewing");
                TestHeaderDialog(form);
                Assert(form.GetType().GetMethod("OpenClicked", BindingFlags.Instance | BindingFlags.NonPublic) == null &&
                    form.GetType().GetMethod("DisplayVerifiedFile", BindingFlags.Instance | BindingFlags.NonPublic) == null,
                    "standalone package verification handler is removed");
                MethodInfo readGenerated = form.GetType().GetMethod("ReadGeneratedHeader", BindingFlags.Instance | BindingFlags.NonPublic);
                byte[] generatedBytes = File.ReadAllBytes(package);
                byte[] snapshot = (byte[])readGenerated.Invoke(form, null);
                Assert(snapshot.Length == 4096, "generated header snapshot fixed boundary");
                byte[] changed = (byte[])generatedBytes.Clone(); changed[0] ^= 1; File.WriteAllBytes(package, changed);
                bool headerRejected = false;
                try { readGenerated.Invoke(form, null); } catch (TargetInvocationException ex) { headerRejected = ex.InnerException is IOException || ex.InnerException is InvalidDataException; }
                Assert(headerRejected, "changed header rejected before opening viewer");
                File.WriteAllBytes(package, generatedBytes); File.Delete(package);
                bool missingRejected = false;
                try { readGenerated.Invoke(form, null); } catch (TargetInvocationException ex) { missingRejected = ex.InnerException is IOException || ex.InnerException is InvalidDataException; }
                Assert(missingRejected, "missing generated package rejected before viewing");
                File.WriteAllBytes(package, generatedBytes);
                changed = (byte[])generatedBytes.Clone(); changed[4096] ^= 1; File.WriteAllBytes(package, changed);
                Assert(Convert.ToBase64String((byte[])readGenerated.Invoke(form, null)) == Convert.ToBase64String(snapshot), "header viewer does not claim payload integrity verification");
                File.WriteAllBytes(package, generatedBytes);
                TestUpgradePage(form, work, package);
                string allResults = Find(form, "ResultDetails").Text;
                int resultStart = allResults.LastIndexOf("打包并校验成功", StringComparison.Ordinal);
                int resultEnd = resultStart < 0 ? -1 : allResults.IndexOf("\n[", resultStart, StringComparison.Ordinal);
                string result = resultStart < 0 ? "" : (resultEnd < 0 ? allResults.Substring(resultStart) : allResults.Substring(resultStart, resultEnd - resultStart));
                Assert(result.Contains("打包并校验成功") && result.Contains(package) && result.Contains("联合包大小"), "useful result retained");
                Assert(!result.Contains("包格式") && !result.Contains("包头") && !result.Contains("MD5") && !result.Contains("0x"), "format internals removed from success report");

                Assert(((TextBox)Find(form, "FtpFilePath")).Text == package, "generated package is default FTP source");
                {
                Type formType = form.GetType();
                FieldInfo packageMode = formType.GetField("ftpPackageSource", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert((bool)packageMode.GetValue(form), "generated source retains package verification");
                MethodInfo setSource = formType.GetMethod("SetFtpFile", BindingFlags.Instance | BindingFlags.NonPublic);
                setSource.Invoke(form, new object[] { ordinary, false });
                Assert(((TextBox)Find(form, "FtpFilePath")).Text == ordinary && !(bool)packageMode.GetValue(form), "ordinary source switches upload mode");

                setSource.Invoke(form, new object[] { package, true });
                Assert(((TextBox)Find(form, "FtpFilePath")).Text == package && (bool)packageMode.GetValue(form), "generated source restores verification mode");
                    MethodInfo setBusy = formType.GetMethod("SetFtpBusy", BindingFlags.Instance | BindingFlags.NonPublic);
                    string[] guarded = { "FtpDirectoryButton", "FtpUploadButton", "FtpBrowseFile", "FtpAddress", "FtpUser", "FtpPassword", "BuildButton" };
                    setBusy.Invoke(form, new object[] { true });
                    foreach (string name in guarded) Assert(!Find(form, name).Enabled, "busy disables " + name);
                    setBusy.Invoke(form, new object[] { false });
                    foreach (string name in guarded) Assert(Find(form, name).Enabled, "idle restores " + name);
                    using (Bitmap image = new Bitmap(form.Width, form.Height))
                    { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(work, "inline-ftp-render.png")); }
                }
                Assert(((TextBox)Find(form, "Path_M4")).Text == input && ((TextBox)Find(form, "OutputPath")).Text == package, "FTP roundtrip preserves main window state");
                ((Button)Find(form, "Clear_M4")).PerformClick();

                Application.DoEvents();
                Assert(grid.Rows.Count == 0, "clearing final module removes preview row");
                Directory.CreateDirectory(args[1]);
                using (Bitmap image = new Bitmap(form.Width, form.Height))
                { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(args[1], "form-render.png")); }
                int selected = 0;
                foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
                {
                    string path = Path.Combine(work, type + "_V001B02.bin");
                    byte[] image = new byte[17 + selected];
                    File.WriteAllBytes(path, type == "M4" ? TestSupport.WithM4Header(image) : image);
                    object selectedRow = null;
                    foreach (object row in (System.Collections.IEnumerable)form.GetType().GetField("rows", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form))
                        if (row.GetType().GetField("Type").GetValue(row).ToString() == type) selectedRow = row;
                    form.GetType().GetMethod("SetInputFile", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { selectedRow, path });
                    Assert(Find(form, "Name_" + type).Text == type + "_V001B02" && Find(form, "Version_" + type).Text == "V001B02", "five-file fixture uses real filename extraction " + type);
                    selected++;
                    Assert(grid.Rows.Count == selected, "dynamic preview selected count " + selected);
                }
                string fivePackage = Path.Combine(work, "five-" + Guid.NewGuid().ToString("N") + ".bin");
                ((TextBox)Find(form, "OutputPath")).Text = fivePackage;
                ((Button)Find(form, "BuildButton")).PerformClick();
                Application.DoEvents();
                Assert(File.Exists(fivePackage), "five file fixture generated");
                TextBox upgradeLog = (TextBox)Find(form, "UpgradeOperationLog");
                int association = upgradeLog.Text.LastIndexOf("已关联新生成的升级文件：", StringComparison.Ordinal);
                Assert(Find(form, "UpgradePackagePath").Text == fivePackage && association >= 0 &&
                    upgradeLog.Text.Substring(association).Contains(Path.GetFileName(fivePackage)),
                    "newly generated five-file package replaces the upgrade selection");
                string selectedPackage = upgradeLog.Text.Substring(association);
                foreach (string type in new[] { "PFC", "LLC", "M4", "PLC", "ESP32" })
                    Assert(selectedPackage.Contains(type + " V001B02"), "upgrade log lists the target version for " + type);
                ((Button)Find(form, "UpgradePageTab")).PerformClick(); Application.DoEvents();
                using (Bitmap image = new Bitmap(form.Width, form.Height))
                { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(work, "upgrade-five-render.png")); }
                Panel upgradeScroll = (Panel)Find(form, "UpgradeScroll");
                Control upgradeStart = Find(form, "StartUpgradeButton");
                upgradeScroll.ScrollControlIntoView(upgradeStart); Application.DoEvents();
                Assert(upgradeScroll.RectangleToScreen(upgradeScroll.ClientRectangle).Contains(upgradeStart.RectangleToScreen(upgradeStart.ClientRectangle)),
                    "five-file upgrade action remains reachable by scrolling");
                ((Button)Find(form, "PackPageTab")).PerformClick(); Application.DoEvents();
                Assert(grid.Visible && grid.Rows.Count == 5 && grid.DisplayedRowCount(false) >= 5, "all five rows fully displayed");
                int latestReport = resultBox.Text.LastIndexOf("打包并校验成功", StringComparison.Ordinal);
                Assert(latestReport >= 0 && resultBox.Text.Substring(latestReport).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length <= 10,
                    "latest five-file report within ten lines");
                using (Bitmap image = new Bitmap(form.Width, form.Height))
                { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(work, "five-files-render.png")); }
                Control fullContent = resultCard.Parent;
                using (Bitmap image = new Bitmap(fullContent.Width, fullContent.Height))
                {
                    fullContent.DrawToBitmap(image, new Rectangle(Point.Empty, fullContent.Size));
                    image.Save(Path.Combine(work, "five-files-full-content.png"));
                }
                using (Font enlarged = new Font(grid.Font.FontFamily, grid.Font.Size * 1.25F, grid.Font.Style))
                {
                    Font original = grid.Font; grid.Font = enlarged; Application.DoEvents();
                    foreach (DataGridViewRow row in grid.Rows)
                        Assert(row.Height >= enlarged.Height + 4, "preview row fits 125 percent text");
                    Assert(grid.DisplayedRowCount(false) >= 5, "all five rows visible at 125 percent text");
                    using (Bitmap image = new Bitmap(form.Width, form.Height))
                    { form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size)); image.Save(Path.Combine(work, "five-files-125-text.png")); }
                    grid.Font = original;
                }
                TestHelpDialog(form, work);
                TestFilenameWorkflow(form, work);
                TestSecureChipFirmwareWorkflow(form, work);
                TestPlcFirmwareWorkflow(form, work);
                form.Close();
            }
            TestResultHistory(app);
            Console.WriteLine("PASS UI contract assertions=" + assertions + " (not native interactive GUI validation)"); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}

