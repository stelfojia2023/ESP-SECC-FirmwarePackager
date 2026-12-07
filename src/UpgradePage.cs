using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SeccFirmwarePackager
{
    internal sealed class UpgradePage : TableLayoutPanel
    {
        private readonly TextBox packagePath = new TextBox();
        private readonly TextBox packageInfo = new TextBox();
        private readonly Label dragHint = new Label();
        private readonly Label status = new Label();
        private readonly Label transferPercent = new Label();
        private readonly Label lastTaskLabel = new Label();
        private readonly SectionCard logCard = Card("UpgradeOperationLogCard");
        private readonly TextBox operationLog = new TextBox();
        private readonly Button start = new RaisedButton();
        private readonly Button continueButton = new RaisedButton();
        private readonly Button readVersions = new RaisedButton();
        private readonly Button configureIp = new RaisedButton();
        private readonly Button restoreIp = new RaisedButton();
        private readonly Label maintenanceAdapterStatus = FieldLabel("");
        private readonly Label maintenanceIpStatus = FieldLabel("");
        private readonly Button endWait = new RaisedButton();
        private readonly MaintenanceNetwork maintenanceNetwork;
        private MaintenanceConnection maintenanceBinding;
        // WinForms acquires and releases the adapter lease on its UI thread.
        private Mutex maintenanceLease;
        private Guid maintenanceAdapter;
        private CancellationTokenSource observationCancellation;
        private readonly Button browse = new RaisedButton();
        private readonly Button timeoutSettings = new RaisedButton();
        private readonly TextBox localIp = NewInput("LocalDeviceIp", "填写设备 IP 地址");
        private readonly TextBox localPort = NewInput("LocalDevicePort", "填写端口");
        private readonly ToolTip tooltips = new ToolTip();
        private readonly TableLayoutPanel resultBody;
        private readonly TableLayoutPanel upgradeActions = new TableLayoutPanel();
        private readonly TableLayoutPanel upgradeStages = CreateLayout(2);
        private readonly StageDisplay[] stages =
        {
            new StageDisplay(UpgradeStage.Package, "包检验"),
            new StageDisplay(UpgradeStage.Connection, "连接成功"),
            new StageDisplay(UpgradeStage.Transfer, "文件传输"),
            new StageDisplay(UpgradeStage.Validation, "MD5校验"),
            new StageDisplay(UpgradeStage.Installation, "安装完成"),
            new StageDisplay(UpgradeStage.Versions, "版本核对")
        };
        private UpgradeStage completedStages;
        private bool transferStarted;
        private bool upgradeInProgress;
        private bool candidateValid;
        private int selectionRevision;
        private bool busy;
        private bool transferActive;
        private string pendingGeneratedPath;
        private string lastObservedStatus;
        private int connectTimeoutMs = 5000;
        private int blockTimeoutMs = 10000;
        private int operationTimeoutMs = 120000;
        private int waitTimeoutMs = 600000;
        private ObservedTask lastTask;
        private bool canResume;
        private readonly object connectionGate = new object();
        private readonly CancellationTokenSource shutdownCancellation = new CancellationTokenSource();
        private Lup1Connection activeConnection;
        private volatile bool shuttingDown;
        public event Action<string, bool> ResultReported;

        internal bool TransferActive { get { return transferActive; } }

        [Flags]
        private enum UpgradeStage
        {
            None = 0, Package = 1, Connection = 2, Transfer = 4,
            Validation = 8, Installation = 16, Versions = 32
        }

        private sealed class StageDisplay
        {
            public readonly UpgradeStage Stage;
            public readonly Label Title;
            public readonly Label State = FieldLabel("");
            public readonly Panel Line = new Panel { Dock = DockStyle.Fill };

            public StageDisplay(UpgradeStage stage, string title)
            {
                Stage = stage;
                Title = FieldLabel(title);
            }
        }

        private sealed class ObservedTask
        {
            public IPAddress Address;
            public int Port;
            public MaintenanceConnection Binding;
            public LocalUpgradeSnapshot Snapshot;
            public byte[] Task;
            public IList<LupVersion> Before;
            public IList<LupVersion> Latest;
            public int CandidateRevision;
            public bool ReceiptUnconfirmed;
            public bool Ended;
            public UpgradeStage CompletedStages;
            public string VersionResult = "版本待核对";
            public string LastVersionLog;
            public string Endpoint { get { return new IPEndPoint(Address, Port).ToString(); } }
        }

        public UpgradePage(MaintenanceNetwork maintenanceNetwork)
        {
            this.maintenanceNetwork = maintenanceNetwork;
            Name = "UpgradePage"; Dock = DockStyle.Fill; BackColor = UiColors.Canvas;
            Padding = new Padding(18, 4, 18, 14); Margin = Padding.Empty;
            ColumnCount = 1; RowCount = 4;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 156));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 116));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
            RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            SectionCard packageCard = Card("UpgradePackageCard");
            TableLayoutPanel packageBody = CreateLayout(3);
            packageBody.ColumnCount = 2;
            packageBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 53));
            packageBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
            packageBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            packageBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            packageBody.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            packageBody.Controls.Add(Title("升级文件"), 0, 0);

            packagePath.Name = "UpgradePackagePath"; packagePath.AccessibleName = "升级 BIN 文件";
            packagePath.ReadOnly = true; packagePath.AllowDrop = true;
            packagePath.DragEnter += PackageDragEnter; packagePath.DragDrop += PackageDragDrop;
            packagePath.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (busy) return;
                if (!e.Control || e.KeyCode != Keys.V) return;
                e.SuppressKeyPress = true;
                try { SelectPackage(Clipboard.GetText().Trim().Trim('"')); }
                catch (Exception) { SetError("无法读取剪贴板中的文件路径。"); }
            };
            packagePath.TextChanged += delegate
            {
                selectionRevision++;
                candidateValid = false;
                UpdateStart();
                dragHint.Visible = String.IsNullOrWhiteSpace(packagePath.Text);
                tooltips.SetToolTip(packagePath, packagePath.Text);
            };
            SoftField pathField = new SoftField(packagePath, false) { Dock = DockStyle.Fill, AllowDrop = true };
            pathField.DragEnter += PackageDragEnter; pathField.DragDrop += PackageDragDrop;
            dragHint.Name = "UpgradePackageHint"; dragHint.Text = "拖入 BIN 文件或点击右侧选择";
            dragHint.Dock = DockStyle.Fill; dragHint.TextAlign = ContentAlignment.MiddleLeft;
            dragHint.BackColor = UiColors.Field; dragHint.ForeColor = UiColors.Muted;
            dragHint.AutoEllipsis = true; dragHint.AllowDrop = true;
            dragHint.Click += delegate { packagePath.Focus(); };
            dragHint.DragEnter += PackageDragEnter; dragHint.DragDrop += PackageDragDrop;
            pathField.Controls.Add(dragHint); dragHint.BringToFront();

            browse.Name = "UpgradeBrowsePackage"; browse.Text = "选择升级 BIN";
            browse.AccessibleName = "选择升级 BIN"; browse.Dock = DockStyle.Fill;
            Style(browse, false); browse.BackColor = UiColors.ButtonIcon;
            ((RaisedButton)browse).IconOnly = true; ((RaisedButton)browse).Glyph = ButtonGlyph.Folder;
            tooltips.SetToolTip(browse, "选择升级 BIN");
            browse.Click += delegate
            {
                using (OpenFileDialog dialog = new OpenFileDialog { Title = "选择升级 BIN", Filter = "BIN 文件 (*.bin)|*.bin", CheckFileExists = true })
                    if (dialog.ShowDialog(FindForm()) == DialogResult.OK) SelectPackage(dialog.FileName);
            };
            TableLayoutPanel pathLine = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            pathLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); pathLine.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
            pathLine.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            pathLine.Controls.Add(pathField, 0, 0); pathLine.Controls.Add(browse, 1, 0);
            packageBody.Controls.Add(pathLine, 0, 1);
            packageInfo.Name = "UpgradePackageInfo"; packageInfo.Multiline = true; packageInfo.ReadOnly = true;
            packageInfo.Dock = DockStyle.Fill; packageInfo.BorderStyle = BorderStyle.None; packageInfo.WordWrap = true;
            packageInfo.ScrollBars = ScrollBars.Vertical; packageInfo.BackColor = UiColors.Card; packageInfo.ForeColor = UiColors.Muted;
            packageInfo.AccessibleName = "升级文件内容";
            packageInfo.Margin = new Padding(12, 3, 3, 3);
            packageBody.Controls.Add(packageInfo, 1, 0);
            packageBody.SetRowSpan(packageInfo, 3);
            packageCard.Controls.Add(packageBody); Controls.Add(packageCard, 0, 0);

            SectionCard settingsCard = Card("UpgradeSettingsCard");
            settingsCard.Controls.Add(BuildLocalSettings()); Controls.Add(settingsCard, 0, 1);

            SectionCard resultCard = Card("UpgradeResultCard");
            resultBody = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty, BackColor = Color.Transparent };
            resultBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); resultBody.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 558));
            resultBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            resultBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            TableLayoutPanel statusBody = CreateLayout(2);
            statusBody.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            statusBody.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            status.Name = "UpgradeStatus"; status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleLeft;
            status.ForeColor = UiColors.Muted; status.AutoEllipsis = true; status.AccessibleName = "设备升级状态";
            status.Margin = new Padding(3, 0, 3, 0);
            statusBody.Controls.Add(status, 0, 0);
            resultBody.Controls.Add(statusBody, 0, 0);
            start.Name = "StartUpgradeButton"; start.Text = "开始升级"; start.Enabled = false; start.Size = new Size(180, 40);
            start.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top; start.Margin = new Padding(3, 2, 3, 3);
            Style(start, true); start.Click += StartClicked;
            upgradeActions.Dock = DockStyle.Fill; upgradeActions.Margin = Padding.Empty;
            upgradeActions.ColumnCount = 3; upgradeActions.RowCount = 1;
            upgradeActions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186));
            upgradeActions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186));
            upgradeActions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186));
            // 40 px buttons need 45 px including their 2 px top and 3 px bottom margins.
            upgradeActions.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
            upgradeActions.Controls.Add(start, 0, 0);
            PrepareSecondaryButton(readVersions, "ReadFirmwareVersionsButton", "读取版本");
            readVersions.Size = start.Size; readVersions.Margin = start.Margin; readVersions.Anchor = start.Anchor;
            readVersions.Click += ReadFirmwareVersionsClicked;
            upgradeActions.Controls.Add(readVersions, 1, 0);
            resultBody.Controls.Add(upgradeActions, 1, 0);
            upgradeStages.Name = "UpgradeStages"; upgradeStages.AccessibleName = "本地升级流程";
            upgradeStages.ColumnCount = stages.Length;
            upgradeStages.RowStyles.Add(new RowStyle(SizeType.Absolute, 7));
            upgradeStages.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            transferPercent.Name = "UpgradeTransferPercent";
            transferPercent.AutoSize = true;
            transferPercent.Margin = new Padding(4, 0, 0, 0);
            transferPercent.Visible = false;
            for (int i = 0; i < stages.Length; ++i)
            {
                StageDisplay stage = stages[i];
                upgradeStages.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / stages.Length));
                stage.Line.Name = "UpgradeStageLine" + (i + 1);
                upgradeStages.Controls.Add(stage.Line, i, 0);

                FlowLayoutPanel caption = new FlowLayoutPanel
                {
                    Anchor = AnchorStyles.None, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = Padding.Empty, WrapContents = false, BackColor = Color.Transparent
                };
                stage.Title.Name = "UpgradeStage" + (i + 1);
                stage.Title.AutoSize = true;
                stage.Title.Dock = DockStyle.None;
                caption.Controls.Add(stage.Title);
                if (stage.Stage == UpgradeStage.Transfer) caption.Controls.Add(transferPercent);
                stage.State.Name = "UpgradeStageState" + (i + 1);
                stage.State.AutoSize = true;
                stage.State.Dock = DockStyle.None;
                stage.State.Margin = new Padding(4, 0, 0, 0);
                caption.Controls.Add(stage.State);
                upgradeStages.Controls.Add(caption, i, 1);
            }
            ShowUpgradeStages(UpgradeStage.None);
            resultBody.Controls.Add(upgradeStages, 0, 1); resultBody.SetColumnSpan(upgradeStages, 2);
            lastTaskLabel.Name = "UpgradeLastTask"; lastTaskLabel.Dock = DockStyle.Fill;
            lastTaskLabel.ForeColor = UiColors.Muted; lastTaskLabel.AutoEllipsis = true;
            lastTaskLabel.TextAlign = ContentAlignment.MiddleLeft;
            lastTaskLabel.Margin = status.Margin;
            statusBody.Controls.Add(lastTaskLabel, 0, 1);
            continueButton.Name = "ContinueUpgradeButton"; continueButton.Text = "继续等待";
            continueButton.Size = new Size(180, 40); continueButton.Margin = new Padding(3, 2, 3, 3);
            continueButton.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            Style(continueButton, false); continueButton.Click += ContinueClicked;
            FlowLayoutPanel waitActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false,
                FlowDirection = FlowDirection.RightToLeft, BackColor = Color.Transparent
            };
            waitActions.Controls.Add(continueButton);
            PrepareSecondaryButton(endWait, "EndUpgradeWaitButton", "结束等待");
            endWait.Size = continueButton.Size; endWait.Margin = continueButton.Margin; endWait.Click += EndWaitClicked;
            tooltips.SetToolTip(endWait, "结束工具查询，设备可继续安装");
            waitActions.Controls.Add(endWait);
            upgradeActions.Controls.Add(waitActions, 2, 0);
            resultCard.Controls.Add(resultBody); Controls.Add(resultCard, 0, 2);

            TableLayoutPanel logBody = CreateLayout(2);
            logBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            logBody.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            logBody.Controls.Add(Title("升级日志"), 0, 0);
            operationLog.Name = "UpgradeOperationLog"; operationLog.AccessibleName = "升级日志";
            operationLog.Dock = DockStyle.Fill; operationLog.Multiline = true; operationLog.ReadOnly = true;
            operationLog.ScrollBars = ScrollBars.Vertical; operationLog.BackColor = UiColors.Field;
            operationLog.ForeColor = UiColors.Ink;
            logBody.Controls.Add(operationLog, 0, 1);
            logCard.Controls.Add(logBody); Controls.Add(logCard, 0, 3);
            SetLocalStatus("准备本地升级。", false);
            UpdateStart();
        }

        private static SectionCard Card(string name)
        {
            return new SectionCard { Name = name, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(12, 8, 12, 10) };
        }

        private static TableLayoutPanel CreateLayout(int rows)
        {
            return new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows, Margin = Padding.Empty, BackColor = Color.Transparent };
        }

        private static Label Title(string text)
        {
            return new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = UiColors.Ink, Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold), Margin = Padding.Empty };
        }

        private static Label FieldLabel(string text)
        {
            return new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = UiColors.Muted, Margin = Padding.Empty };
        }

        internal static void Style(Button button, bool selected)
        {
            button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0; button.UseVisualStyleBackColor = false;
            button.Font = new Font("Microsoft YaHei UI", 9F, selected ? FontStyle.Bold : FontStyle.Regular);
            button.BackColor = selected ? UiColors.ButtonPrimary : UiColors.ButtonSecondary;
            button.ForeColor = UiColors.Ink; button.Cursor = Cursors.Hand;
        }

        private static void PrepareSecondaryButton(Button button, string name, string text)
        {
            button.Name = name; button.Text = text; button.AccessibleName = text;
            button.Size = new Size(140, 32); button.Margin = new Padding(0, 2, 8, 2); Style(button, false);
        }

        private static TextBox NewInput(string name, string hint)
        {
            return new PlaceholderTextBox { Name = name, PlaceholderText = hint, AccessibleName = name };
        }

        private TableLayoutPanel BuildLocalSettings()
        {
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 3, Margin = Padding.Empty, BackColor = Color.Transparent };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            localIp.Text = MaintenanceNetwork.DeviceAddress.ToString();
            localPort.Text = MaintenanceNetwork.DevicePort.ToString();
            layout.Controls.Add(FieldLabel("设备 IP"), 0, 0);
            layout.Controls.Add(new SoftField(localIp, false) { Dock = DockStyle.Fill }, 1, 0);
            layout.Controls.Add(FieldLabel("端口"), 2, 0);
            layout.Controls.Add(new SoftField(localPort, false) { Dock = DockStyle.Fill }, 3, 0);
            timeoutSettings.Name = "UpgradeTimeoutSettings"; timeoutSettings.Text = "超时设置";
            timeoutSettings.Dock = DockStyle.Fill; Style(timeoutSettings, false);
            timeoutSettings.Click += delegate
            {
                if (busy) return;
                using (UpgradeTimeoutDialog dialog = new UpgradeTimeoutDialog(connectTimeoutMs, blockTimeoutMs, operationTimeoutMs, waitTimeoutMs))
                {
                    if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                    connectTimeoutMs = dialog.ConnectMs; blockTimeoutMs = dialog.BlockMs;
                    operationTimeoutMs = dialog.OperationMs; waitTimeoutMs = dialog.WaitMs;
                }
            };
            layout.Controls.Add(timeoutSettings, 4, 0);
            TableLayoutPanel networkActions = CreateLayout(1);
            networkActions.ColumnCount = 3;
            networkActions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
            networkActions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
            networkActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            PrepareSecondaryButton(configureIp, "ConfigureMaintenanceIpButton", "一键配 IP");
            PrepareSecondaryButton(restoreIp, "RestoreMaintenanceIpButton", "一键还原");
            configureIp.Size = restoreIp.Size = new Size(124, 30);
            configureIp.Click += delegate { ChangeMaintenanceIp(false); };
            restoreIp.Click += delegate { ChangeMaintenanceIp(true); };
            networkActions.Controls.Add(configureIp, 0, 0);
            networkActions.Controls.Add(restoreIp, 1, 0);
            maintenanceAdapterStatus.Name = "MaintenanceAdapterStatus";
            maintenanceAdapterStatus.AutoEllipsis = true;
            networkActions.Controls.Add(maintenanceAdapterStatus, 2, 0);
            layout.Controls.Add(networkActions, 0, 1);
            layout.SetColumnSpan(networkActions, 5);
            maintenanceIpStatus.Name = "MaintenanceIpStatus";
            maintenanceIpStatus.AutoEllipsis = true;
            layout.Controls.Add(maintenanceIpStatus, 0, 2);
            layout.SetColumnSpan(maintenanceIpStatus, 5);
            return layout;
        }

        private void UpdateStart()
        {
            start.Text = upgradeInProgress ? "升级处理中…" : "开始升级";
            start.Enabled = candidateValid && !busy;
            readVersions.Enabled = !busy;
            configureIp.Enabled = !busy;
            restoreIp.Enabled = !busy && maintenanceNetwork.HasSnapshots;
            UpdateResumeLayout();
        }

        private void ChangeMaintenanceIp(bool restoring)
        {
            if (busy) return;
            busy = true;
            UpdateStart();
            maintenanceAdapterStatus.Text = "";
            tooltips.SetToolTip(maintenanceAdapterStatus, null);
            SetMaintenanceStatus("正在查找已接线的实体有线网卡。", false);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    IList<MaintenanceAdapter> candidates = maintenanceNetwork.Candidates(restoring);
                    PostToUi(delegate
                    {
                        if (candidates.Count == 0)
                        {
                            FinishMaintenance(null, restoring ? "请重新连接保留原配置的实体有线网卡。" :
                                "未找到已接线的实体有线网卡。", true);
                            return;
                        }

                        if (candidates.Count > 1) SetMaintenanceStatus("请选择维护网卡。", false);
                        MaintenanceAdapter adapter = candidates.Count == 1 ? candidates[0] : SelectMaintenanceAdapter(candidates);
                        if (shuttingDown) return;
                        if (adapter == null)
                        {
                            SetMaintenanceStatus("", false);
                            Finish(null, false);
                            return;
                        }
                        if (!restoring || maintenanceAdapter == adapter.Id) maintenanceBinding = null;
                        maintenanceAdapterStatus.Text = "网卡：" + adapter.Name;
                        tooltips.SetToolTip(maintenanceAdapterStatus, maintenanceAdapterStatus.Text);
                        SetMaintenanceStatus(restoring ? "正在读取原网卡配置记录。" : "正在读取网卡 IPv4 配置。", false);
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                string message;
                                MaintenanceConnection binding = null;
                                Action<string> report = text => PostToUi(delegate { SetMaintenanceStatus(text, false); });
                                if (restoring) message = maintenanceNetwork.Restore(adapter, report);
                                else binding = maintenanceNetwork.Configure(adapter, report, out message);
                                PostToUi(delegate
                                {
                                    if (!restoring)
                                    {
                                        maintenanceBinding = binding;
                                        maintenanceAdapter = adapter.Id;
                                        localIp.Text = MaintenanceNetwork.DeviceAddress.ToString();
                                        localPort.Text = MaintenanceNetwork.DevicePort.ToString();
                                    }
                                    else if (maintenanceAdapter == adapter.Id) maintenanceBinding = null;
                                    FinishMaintenance(adapter, message, false);
                                });
                            }
                            catch (Exception ex) { PostToUi(delegate { FinishMaintenance(adapter, ex.Message, true); }); }
                        });
                    });
                }
                catch (Exception ex) { PostToUi(delegate { FinishMaintenance(null, ex.Message, true); }); }
            });
        }

        private void SetMaintenanceStatus(string message, bool error)
        {
            SetStatus(maintenanceIpStatus, message, error);
        }

        private void FinishMaintenance(MaintenanceAdapter adapter, string message, bool error)
        {
            SetMaintenanceStatus(message, error);
            ReportResult(adapter == null ? message : adapter.Name + "：" + message, error);
            Finish(null, false);
        }

        private MaintenanceAdapter SelectMaintenanceAdapter(IList<MaintenanceAdapter> candidates)
        {
            using (Form dialog = new Form
            {
                Name = "MaintenanceAdapterDialog", Text = "选择维护网卡",
                ClientSize = new Size(510, 106), FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent,
                Font = Font, AutoScaleMode = AutoScaleMode.Dpi, BackColor = UiColors.Canvas, ForeColor = UiColors.Ink
            })
            {
                ComboBox adapters = new ComboBox
                {
                    Name = "MaintenanceAdapterChoice", AccessibleName = "已接线的实体有线网卡",
                    DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(14, 14), Width = 482,
                    BackColor = UiColors.Field, ForeColor = UiColors.Ink
                };
                foreach (MaintenanceAdapter adapter in candidates) adapters.Items.Add(adapter);
                Button accept = new RaisedButton { Name = "ConfirmMaintenanceAdapter", Text = "确定", Enabled = false,
                    DialogResult = DialogResult.OK, Location = new Point(324, 62), Size = new Size(82, 30) };
                Button cancel = new RaisedButton { Text = "取消", DialogResult = DialogResult.Cancel,
                    Location = new Point(414, 62), Size = new Size(82, 30) };
                Style(accept, true);
                Style(cancel, false);
                adapters.SelectedIndexChanged += delegate { accept.Enabled = adapters.SelectedIndex >= 0; };
                dialog.AcceptButton = accept;
                dialog.CancelButton = cancel;
                dialog.Controls.Add(adapters);
                dialog.Controls.Add(accept);
                dialog.Controls.Add(cancel);
                return dialog.ShowDialog(FindForm()) == DialogResult.OK ? (MaintenanceAdapter)adapters.SelectedItem : null;
            }
        }

        private void EndWaitClicked(object sender, EventArgs args)
        {
            if (observationCancellation == null || observationCancellation.IsCancellationRequested) return;
            observationCancellation.Cancel();
            Lup1Connection connection;
            lock (connectionGate) { connection = activeConnection; }
            CloseConnection(connection);
            UpdateStart();
        }

        private void UpdateResumeLayout()
        {
            if (resultBody == null) return;
            bool show = lastTask != null &&
                (canResume || selectionRevision != lastTask.CandidateRevision);
            lastTaskLabel.Visible = show;
            bool observing = observationCancellation != null;
            endWait.Visible = observing;
            endWait.Enabled = observing && !observationCancellation.IsCancellationRequested;
            continueButton.Visible = show && canResume && !observing;
            continueButton.Enabled = show && canResume && !busy;
            if (show)
            {
                lastTaskLabel.Text = (canResume ? "可继续等待：" : "最近任务：") + lastTask.Endpoint +
                    " " + Path.GetFileName(lastTask.Snapshot.Path);
                if (selectionRevision != lastTask.CandidateRevision &&
                    String.Equals(packagePath.Text, lastTask.Snapshot.Path, StringComparison.OrdinalIgnoreCase))
                    lastTaskLabel.Text += "（路径已用于新包）";
                StringBuilder details = new StringBuilder("设备：" + lastTask.Endpoint + "\r\n任务包：" + lastTask.Snapshot.Path);
                for (int i = 0; i < lastTask.Snapshot.Report.Entries.Count; i++)
                {
                    FirmwareEntry entry = lastTask.Snapshot.Report.Entries[i];
                    details.Append("\r\n").Append(Packager.DisplayName(entry.Type)).Append("  目标：").Append(entry.Version);
                    if (lastTask.Before != null) details.Append("  升级前：").Append(VersionText(lastTask.Before[i]));
                    if (lastTask.Latest != null) details.Append("  当前：").Append(VersionText(lastTask.Latest[i]));
                }
                tooltips.SetToolTip(lastTaskLabel, details.ToString());
            }
        }

        private void PostToUi(Action action)
        {
            if (shuttingDown || IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private MaintenanceConnection BindingFor(IPAddress address, int port)
        {
            return MaintenanceNetwork.DeviceAddress.Equals(address) && port == MaintenanceNetwork.DevicePort ? maintenanceBinding : null;
        }

        private bool TryLeaseAdapter(MaintenanceConnection binding)
        {
            if (binding == null) return true;
            try { maintenanceLease = MaintenanceNetwork.LockAdapter(binding.Adapter); }
            catch (Exception ex)
            {
                if (!(ex is InvalidOperationException || ex is UnauthorizedAccessException)) throw;
                SetLocalStatus(ex.Message, true);
                ReportResult(ex.Message, true);
                return false;
            }
            return true;
        }

        private void ReleaseAdapter()
        {
            if (maintenanceLease == null) return;
            maintenanceLease.ReleaseMutex();
            maintenanceLease.Dispose();
            maintenanceLease = null;
        }

        private Lup1Connection Connect(IPAddress address, int port, int timeoutMs,
            MaintenanceConnection binding, CancellationToken? observation = null)
        {
            if (shuttingDown) throw new OperationCanceledException("工具已关闭。");
            CancellationToken cancellation = observation ?? shutdownCancellation.Token;
            Lup1Connection connection = new Lup1Connection(address, port, timeoutMs, cancellation,
                binding == null ? null : binding.BeginConnect);
            lock (connectionGate)
            {
                if (cancellation.IsCancellationRequested)
                {
                    connection.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
                activeConnection = connection;
            }
            return connection;
        }

        private void CloseConnection(Lup1Connection connection)
        {
            if (connection == null) return;
            lock (connectionGate)
            {
                if (Object.ReferenceEquals(activeConnection, connection)) activeConnection = null;
            }
            connection.Dispose();
        }

        internal void ShutdownClient()
        {
            Lup1Connection connection;
            lock (connectionGate)
            {
                shuttingDown = true;
                connection = activeConnection;
                activeConnection = null;
            }
            shutdownCancellation.Cancel();
            if (connection != null) connection.Dispose();
            ReleaseAdapter();
        }

        private void Finish(string message, bool error)
        {
            ReleaseAdapter();
            busy = false;
            if (upgradeInProgress)
            {
                upgradeInProgress = false;
                ShowUpgradeStages(completedStages);
            }
            if (observationCancellation != null)
            {
                observationCancellation.Dispose();
                observationCancellation = null;
            }
            transferActive = false;
            packagePath.Enabled = true;
            browse.Enabled = true;
            localIp.Enabled = true;
            localPort.Enabled = true;
            timeoutSettings.Enabled = true;
            if (message != null)
            {
                SetLocalStatus(message, error);
                ReportResult(message, error);
            }
            if (!String.IsNullOrEmpty(pendingGeneratedPath))
            {
                string next = pendingGeneratedPath;
                pendingGeneratedPath = null;
                SelectPackage(next);
            }
            UpdateStart();
        }

        private void ShowUpgradeStages(UpgradeStage completed)
        {
            completedStages = completed;
            bool findCurrent = upgradeInProgress;
            foreach (StageDisplay stage in stages)
            {
                bool done = (completed & stage.Stage) != 0;
                bool current = !done && findCurrent && (stage.Stage != UpgradeStage.Transfer || transferStarted);
                if (!done) findCurrent = false;
                string stageState = done ? "已完成" : current ? "当前阶段" : "未开始";
                stage.Title.AccessibleName = stage.Title.Text + "，" + stageState;
                tooltips.SetToolTip(stage.Title, stage.Title.AccessibleName);
                Color textColor = done ? UiColors.Success : current ? UiColors.Ink : UiColors.Muted;
                stage.Title.ForeColor = stage.State.ForeColor = textColor;
                stage.State.Text = done ? "已完成" : current ? "当前" : "";
                stage.State.Visible = done || current;
                stage.Line.BackColor = done ? UiColors.Success : current ? UiColors.Blue : UiColors.Border;
                stage.Line.Margin = new Padding(4, current ? 0 : 2, 4, current ? 0 : 2);
                if (stage.Stage == UpgradeStage.Transfer) transferPercent.ForeColor = textColor;
            }
        }

        private void CompleteStage(UpgradeStage stage, ObservedTask task = null)
        {
            ShowUpgradeStages(completedStages | stage);
            if (task != null) task.CompletedStages = completedStages;
        }

        private void SetLocalStatus(string message, bool error)
        {
            SetStatus(status, message, error);
        }

        private void SetStatus(Label label, string message, bool error)
        {
            label.ForeColor = error ? UiColors.Error : UiColors.Muted;
            label.Text = message;
            tooltips.SetToolTip(label, message);
        }

        private void ShowTransferPercent(int? percent)
        {
            transferPercent.Text = percent.HasValue ? percent.Value + "%" : "";
            transferPercent.AccessibleName = "文件传输进度 " + transferPercent.Text;
            transferPercent.Visible = percent.HasValue;
        }

        private void SetTransferProgress(int percent)
        {
            ShowTransferPercent(percent);
            SetLocalStatus(percent == 100 ? "包传输进度：100%；等待设备确认 MD5 校验。" : "包传输进度：" + percent + "%", false);
        }

        private void ReportResult(string message, bool error)
        {
            operationLog.AppendText("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "] " +
                message.Replace("\r\n", "；").Replace("\n", "；").TrimEnd('\r') + Environment.NewLine);
            operationLog.SelectionStart = operationLog.TextLength;
            operationLog.ScrollToCaret();
            Action<string, bool> handler = ResultReported;
            if (handler != null) handler(message, error);
        }

        private static string VersionText(LupVersion version)
        {
            return version.Status == 0 ? version.Value :
                version.Status == 1 ? "未就绪" : version.Status == 2 ? "不支持查询" : "不可用";
        }

        private void LogVersionComparison(ObservedTask observed, IList<LupVersion> versions)
        {
            StringBuilder text = new StringBuilder("运行版本对比：");
            for (int i = 0; i < versions.Count; i++)
            {
                if (i != 0) text.Append("；");
                FirmwareEntry entry = observed.Snapshot.Report.Entries[i];
                LupVersion current = versions[i];
                text.Append(Packager.DisplayName(entry.Type)).Append(" 升级前：").Append(VersionText(observed.Before[i]))
                    .Append(" / 目标：").Append(entry.Version).Append(" / 当前：").Append(VersionText(current));
                if (current.Status == 0)
                    text.Append(String.Equals(current.Value, entry.Version, StringComparison.Ordinal) ? "（一致）" : "（不一致）");
            }
            string message = text.ToString();
            if (observed.LastVersionLog == message) return;
            observed.LastVersionLog = message;
            ReportResult(message, false);
        }

        private void ReadFirmwareVersionsClicked(object sender, EventArgs e)
        {
            if (busy) return;
            IPAddress address;
            int port;
            if (!IPAddress.TryParse(localIp.Text.Trim(), out address) ||
                !Int32.TryParse(localPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                ReportResult("读取固件版本：请输入有效的设备 IP 和端口。", true);
                return;
            }
            string endpoint = new IPEndPoint(address, port).ToString();
            int timeout = connectTimeoutMs;
            MaintenanceConnection binding = BindingFor(address, port);
            if (!TryLeaseAdapter(binding)) return;
            busy = true;
            packagePath.Enabled = false; browse.Enabled = false;
            localIp.Enabled = false; localPort.Enabled = false; timeoutSettings.Enabled = false;
            readVersions.Text = "正在读取…";
            UpdateStart();
            ThreadPool.QueueUserWorkItem(delegate
            {
                Lup1Connection connection = null;
                StringBuilder result = new StringBuilder("设备：" + endpoint);
                bool error = false;
                try
                {
                    FirmwareEntry[] targets = {
                        new FirmwareEntry { Type = FirmwareType.PFC }, new FirmwareEntry { Type = FirmwareType.LLC },
                        new FirmwareEntry { Type = FirmwareType.M4 }, new FirmwareEntry { Type = FirmwareType.PLC },
                        new FirmwareEntry { Type = FirmwareType.ESP32 }
                    };
                    connection = Connect(address, port, timeout, binding);
                    foreach (LupVersion version in connection.QueryVersions(targets, timeout))
                        result.Append("\r\n").Append(version.Type).Append("：").Append(VersionText(version));
                }
                catch (Exception ex)
                {
                    error = true;
                    result.Append("\r\n读取固件版本失败：").Append(ex.Message);
                }
                finally { CloseConnection(connection); }
                PostToUi(delegate
                {
                    readVersions.Text = "读取版本";
                    Finish(null, false);
                    ReportResult("读取固件版本：" + result, error);
                });
            });
        }

        private void DisplayVersions(PackageReport report, IList<LupVersion> versions, IList<LupVersion> before)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < report.Entries.Count; i++)
            {
                if (i > 0) text.Append("\r\n");
                FirmwareEntry entry = report.Entries[i];
                LupVersion version = versions[i];
                text.Append(Packager.DisplayName(entry.Type)).Append("  目标：").Append(entry.Version);
                if (before != null) text.Append("  升级前：").Append(VersionText(before[i]));
                text.Append("  当前：").Append(VersionText(version));
            }
            packageInfo.ForeColor = UiColors.Ink;
            SetInfo(text.ToString());
        }

        private static List<LupVersion> ReadVersions(Lup1Connection connection, PackageReport report, int timeoutMs)
        {
            try { return connection.QueryVersions(report.Entries, timeoutMs); }
            catch (LupDeviceException ex)
            {
                if (ex.Code != 2) throw;
                List<LupVersion> versions = new List<LupVersion>();
                foreach (FirmwareEntry entry in report.Entries)
                    versions.Add(new LupVersion { Type = entry.Type, Status = 2 });
                return versions;
            }
        }

        private static int RemainingQueryTimeout(Stopwatch wait, int waitMs, int queryTimeoutMs)
        {
            long remaining = waitMs - wait.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("等待超时。");
            return (int)Math.Min(queryTimeoutMs, remaining);
        }

        private void ObserveTask(ObservedTask observed, Lup1Connection initialConnection,
            int initialState, int queryTimeoutMs, int waitMs)
        {
            CancellationTokenSource observation = CancellationTokenSource.CreateLinkedTokenSource(shutdownCancellation.Token);
            CancellationToken cancellation = observation.Token;
            PostToUi(delegate { observationCancellation = observation; UpdateStart(); });
            Stopwatch wait = Stopwatch.StartNew();
            Lup1Connection connection = initialConnection;
            LocalUpgradeSnapshot snapshot = observed.Snapshot;
            string lastPhase = null;
            string lastQueryFailure = "";
            try
            {
                while (wait.ElapsedMilliseconds < waitMs)
                {
                    if (shuttingDown) return;
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        if (connection == null)
                            connection = Connect(observed.Address, observed.Port, RemainingQueryTimeout(wait, waitMs, queryTimeoutMs),
                                observed.Binding, cancellation);
                        byte state;
                        if (initialState >= 0) { state = (byte)initialState; initialState = -1; }
                        else
                        {
                            try { state = connection.QueryTask(observed.Task, RemainingQueryTimeout(wait, waitMs, queryTimeoutMs)); }
                            catch (LupDeviceException ex)
                            {
                                if (ex.Code != 11) throw;
                                state = 255;
                            }
                        }
                        if (state == 4)
                        {
                            CloseConnection(connection);
                            connection = null;
                            PostToUi(delegate
                            {
                                lastTask = observed; canResume = false;
                                Finish("设备报告本次任务失败。", true);
                            });
                            return;
                        }
                        bool installationConfirmed = state == 3 && !observed.Ended;
                        if (installationConfirmed) observed.Ended = true;
                        if (observed.ReceiptUnconfirmed && state >= 1 && state <= 3)
                        {
                            observed.ReceiptUnconfirmed = false;
                            ReportAccepted(observed);
                        }
                        string phase = observed.Ended ? "设备任务已结束" : state == 0 ? "设备接收中" :
                            state == 1 ? "设备等待安装" : state == 2 ? "设备安装中" : "设备任务状态未知";
                        string receiptDetail = observed.ReceiptUnconfirmed ? "本次任务结果未确认。" : "";
                        if (phase != lastPhase)
                        {
                            lastPhase = phase;
                            string pending = phase + "，" + observed.VersionResult + "。" + receiptDetail;
                            PostToUi(delegate
                            {
                                if (installationConfirmed) CompleteStage(UpgradeStage.Installation, observed);
                                SetLocalStatus(pending, false);
                            });
                        }
                        List<LupVersion> versions = ReadVersions(connection, snapshot.Report,
                            RemainingQueryTimeout(wait, waitMs, queryTimeoutMs));
                        lastQueryFailure = "";
                        bool matched = true, unsupported = false, mismatch = false;
                        for (int i = 0; i < versions.Count; i++)
                        {
                            if (versions[i].Status == 2) unsupported = true;
                            if (versions[i].Status == 0 &&
                                !String.Equals(versions[i].Value, snapshot.Report.Entries[i].Version, StringComparison.Ordinal))
                                mismatch = true;
                            if (versions[i].Status != 0 ||
                                !String.Equals(versions[i].Value, snapshot.Report.Entries[i].Version, StringComparison.Ordinal))
                                matched = false;
                        }
                        string result = matched ? (observed.Ended ? "版本核对通过" : "当前版本与目标一致") :
                            unsupported ? "部分目标不支持版本查询" : observed.Ended && mismatch ? "版本不一致" : "版本待核对";
                        if (observed.Ended) observed.VersionResult = result;
                        string description = phase + "，" + result + "。" +
                            (matched ? "版本一致不能证明本次重新写入或由本任务导致。" : "") +
                            receiptDetail;
                        bool unknownMatched = !observed.Ended && state == 255 && matched;
                        bool complete = matched && (state == 3 || state == 255);
                        if (complete)
                        {
                            CloseConnection(connection);
                            connection = null;
                        }
                        PostToUi(delegate
                        {
                            observed.Latest = versions;
                            LogVersionComparison(observed, versions);
                            if (selectionRevision == observed.CandidateRevision)
                                DisplayVersions(snapshot.Report, versions, observed.Before);
                            UpdateResumeLayout();
                            SetLocalStatus(description, false);
                            if (lastObservedStatus != description)
                            {
                                lastObservedStatus = description;
                                ReportResult(description, false);
                            }
                            if (complete)
                            {
                                if (observed.Ended) CompleteStage(UpgradeStage.Versions, observed);
                                lastTask = observed; canResume = unknownMatched;
                                Finish(unknownMatched ?
                                    "设备任务状态未知，当前版本与目标一致；本次任务结果未确认。" :
                                    "设备任务已结束，版本核对通过；版本一致不能证明本次重新写入。", false);
                            }
                        });
                        if (complete) return;
                    }
                    catch (LupDeviceException) { throw; }
                    catch (Exception ex)
                    {
                        if (shuttingDown) return;
                        cancellation.ThrowIfCancellationRequested();
                        if (!(ex is IOException || ex is TimeoutException || ex is System.Net.Sockets.SocketException)) throw;
                        lastQueryFailure = " 最近一次查询失败：" + ex.Message;
                        CloseConnection(connection);
                        connection = null;
                        if (wait.ElapsedMilliseconds >= waitMs) break;
                        string message = "设备暂不可达或应答无效，等待重新查询：" + ex.Message;
                        if (observed.Ended)
                            message = "设备任务已结束，" + observed.VersionResult + "；" + message;
                        PostToUi(delegate
                        {
                            SetLocalStatus(message, true);
                            if (lastObservedStatus != message) { lastObservedStatus = message; ReportResult(message, true); }
                        });
                    }
                    int remaining = (int)Math.Max(0, waitMs - wait.ElapsedMilliseconds);
                    if (remaining == 0) break;
                    if (cancellation.WaitHandle.WaitOne(Math.Min(5000, remaining)))
                        cancellation.ThrowIfCancellationRequested();
                }
                CloseConnection(connection);
                connection = null;
                PostToUi(delegate
                {
                    lastTask = observed; canResume = true;
                    string message = observed.Ended ? "等待超时；设备任务已结束，" + observed.VersionResult + "。" :
                        observed.ReceiptUnconfirmed ? "等待超时；结束应答未确认，本次任务结果未确认。" :
                        "等待超时；设备可能仍在等待或执行安装。";
                    Finish(message + lastQueryFailure, false);
                });
            }
            catch (Exception ex)
            {
                if (shuttingDown) return;
                if (cancellation.IsCancellationRequested)
                {
                    CloseConnection(connection);
                    connection = null;
                    PostToUi(delegate
                    {
                        lastTask = observed;
                        canResume = true;
                        string message = observed.Ended ? "已结束等待；设备任务已结束，" + observed.VersionResult + "。" :
                            "已结束工具等待；设备可能仍在等待或执行安装。";
                        Finish(message + lastQueryFailure, false);
                    });
                    return;
                }
                if (!observed.Ended) throw;
                PostToUi(delegate
                {
                    lastTask = observed; canResume = true;
                    Finish("设备任务已结束，" + observed.VersionResult + "；查询失败：" + ex.Message, true);
                });
            }
            finally { CloseConnection(connection); }
        }

        private void ReportAccepted(ObservedTask observed)
        {
            PostToUi(delegate
            {
                CompleteStage(UpgradeStage.Validation, observed);
                transferActive = false;
                SetLocalStatus("设备已接收并校验，安装状态尚未确认。", false);
                ReportResult("设备已接收并校验，安装状态尚未确认。", false);
            });
        }

        private void KeepUnconfirmedEnd(ObservedTask observed, string reason)
        {
            observed.ReceiptUnconfirmed = true;
            PostToUi(delegate
            {
                lastTask = observed; canResume = true;
                Finish("结束应答未确认：" + reason + "；本次任务结果未确认，可继续等待。", true);
            });
        }

        private void ContinueClicked(object sender, EventArgs e)
        {
            if (busy || !canResume || lastTask == null) return;
            ObservedTask observed = lastTask;
            if (!TryLeaseAdapter(observed.Binding)) return;
            int queryTimeout = connectTimeoutMs, waitTimeout = waitTimeoutMs;
            busy = true;
            upgradeInProgress = true;
            transferStarted = (observed.CompletedStages & UpgradeStage.Transfer) != 0;
            ShowUpgradeStages(observed.CompletedStages);
            ShowTransferPercent(transferStarted ? (int?)100 : null);
            packagePath.Enabled = false; browse.Enabled = false;
            localIp.Enabled = false; localPort.Enabled = false; timeoutSettings.Enabled = false;
            lastObservedStatus = null;
            SetLocalStatus("继续等待：" + observed.Endpoint + " " + Path.GetFileName(observed.Snapshot.Path), false);
            ReportResult("继续等待：" + observed.Endpoint + " " + observed.Snapshot.Path, false);
            UpdateStart();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ObserveTask(observed, null, -1, queryTimeout, waitTimeout);
                }
                catch (Exception ex) { PostToUi(delegate { Finish(ex.Message, true); }); }
            });
        }

        private void StartClicked(object sender, EventArgs e)
        {
            if (busy || !candidateValid) return;
            IPAddress address;
            int port;
            if (!IPAddress.TryParse(localIp.Text.Trim(), out address) ||
                !Int32.TryParse(localPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                Finish("请输入有效的设备 IP 和端口。", true);
                return;
            }
            MaintenanceConnection binding = BindingFor(address, port);
            if (!TryLeaseAdapter(binding)) return;
            string path = packagePath.Text;
            string endpoint = new IPEndPoint(address, port).ToString();
            int taskCandidateRevision = selectionRevision;
            int queryTimeout = connectTimeoutMs, blockTimeout = blockTimeoutMs;
            int operationTimeout = operationTimeoutMs, waitTimeout = waitTimeoutMs;
            busy = true;
            upgradeInProgress = true;
            transferStarted = false;
            ShowUpgradeStages(UpgradeStage.None);
            ShowTransferPercent(null);
            packagePath.Enabled = false;
            browse.Enabled = false;
            localIp.Enabled = false;
            localPort.Enabled = false;
            timeoutSettings.Enabled = false;
            UpdateStart();
            SetLocalStatus("正在校验升级包。", false);
            ThreadPool.QueueUserWorkItem(delegate
            {
                LocalUpgradeSnapshot snapshot;
                try { snapshot = LocalUpgradeSnapshot.Load(path); }
                catch (Exception ex)
                {
                    PostToUi(delegate { SetError("联合包校验失败：" + ex.Message, false); Finish("联合包校验失败：" + ex.Message, true); });
                    return;
                }
                try
                {
                    bool packageApproved = false;
                    if (IsDisposed || !IsHandleCreated || shuttingDown) return;
                    Invoke(new Action(delegate
                    {
                        CompleteStage(UpgradeStage.Package);
                        StringBuilder details = new StringBuilder();
                        foreach (FirmwareEntry entry in snapshot.Report.Entries)
                        {
                            details.AppendLine(Packager.DisplayName(entry.Type) + "  目标：" + entry.Version);
                            if (entry.Type != FirmwareType.PLC) continue;
                            if (!entry.Version.StartsWith("maya-", StringComparison.Ordinal))
                                details.AppendLine("PLC 安装要求版本以小写 maya- 开头，请核对。");
                            if (Encoding.UTF8.GetByteCount(entry.Version) >= 15)
                                details.AppendLine("旧固件可能无法查询 15 字节及以上的 PLC 版本。");
                        }
                        string message = "目标设备：" + endpoint + "\r\n将发送以下联合包：\r\n" + snapshot.Path + "\r\n" + details +
                            "\r\n若设备已有待安装包，新固件会保留该包并返回“设备忙”。" +
                            "\r\n旧固件可能用新任务替换待安装旧包，新传输失败后旧包也可能不再安装。" +
                            "\r\n云端下载可能使设备暂时无响应；超时后请稍后人工重试。确定继续？";
                        packageApproved = MessageBox.Show(FindForm(), message, "确认本地升级", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                        if (!packageApproved) { Finish("已取消本地升级。", false); return; }
                        transferActive = true;
                    }));
                    if (!packageApproved || shuttingDown) return;
                    PostToUi(delegate { SetLocalStatus("正在连接设备。", false); });
                    using (Lup1Connection connection = Connect(address, port, queryTimeout, binding))
                    {
                        PostToUi(delegate
                        {
                            CompleteStage(UpgradeStage.Connection);
                            SetLocalStatus("TCP 已连接，正在查询设备状态和升级前版本。", false);
                            ReportResult("TCP 已连接：" + endpoint, false);
                        });
                        byte deviceStatus = connection.QueryStatus(queryTimeout);
                        if (deviceStatus == 1) throw new InvalidDataException("设备已插枪，请先拔枪。");
                        if (deviceStatus == 2) throw new InvalidDataException("设备状态未知，不能发送升级包。");
                        List<LupVersion> before = ReadVersions(connection, snapshot.Report, queryTimeout);
                        bool approved = false;
                        if (IsDisposed || !IsHandleCreated) return;
                        Invoke(new Action(delegate
                        {
                            DisplayVersions(snapshot.Report, before, null);
                            StringBuilder details = new StringBuilder();
                            for (int i = 0; i < snapshot.Report.Entries.Count; i++)
                            {
                                FirmwareEntry entry = snapshot.Report.Entries[i];
                                details.AppendLine(Packager.DisplayName(entry.Type) + "  目标：" + entry.Version + "  升级前：" + VersionText(before[i]));
                            }
                            string message = "目标设备：" + endpoint + "\r\n设备升级前版本：\r\n" + details +
                                "\r\n升级前版本相同或未知时，版本一致不能证明本次重新写入。确定发送？";
                            approved = MessageBox.Show(FindForm(), message, "确认设备版本", MessageBoxButtons.YesNo,
                                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                        }));
                        if (shuttingDown) return;
                        if (!approved)
                        {
                            CloseConnection(connection);
                            PostToUi(delegate { Finish("已取消本地升级。", false); });
                            return;
                        }
                        PostToUi(delegate
                        {
                            SetLocalStatus("等待设备受理升级。", false);
                            ReportResult("开始本地升级：" + snapshot.Path, false);
                        });
                        byte[] task;
                        try { task = connection.BeginPackage(snapshot.Length, operationTimeout); }
                        catch (LupDeviceException) { throw; }
                        catch (Exception ex) { throw new IOException("开始应答未确认，无法查询本次任务：" + ex.Message, ex); }
                        ObservedTask observed = new ObservedTask
                        {
                            Address = address, Port = port, Binding = binding, Snapshot = snapshot, Task = task,
                            Before = before, CandidateRevision = taskCandidateRevision
                        };
                        PostToUi(delegate
                        {
                            observed.CompletedStages = completedStages;
                            lastTask = null;
                            canResume = false;
                            lastObservedStatus = null;
                            UpdateResumeLayout();
                            ReportResult("设备已受理升级：" + endpoint, false);
                            transferStarted = true;
                            ShowUpgradeStages(completedStages);
                            SetTransferProgress(0);
                            ReportResult("包传输进度：0%", false);
                        });
                        int lastProgressBucket = 0;
                        for (int offset = 0; offset < snapshot.Length;)
                        {
                            int length = Math.Min(4096, snapshot.Length - offset);
                            connection.SendBlock(task, offset, snapshot.ReadBlock(offset, length), blockTimeout);
                            offset += length;
                            int percent = offset * 100 / snapshot.Length;
                            bool milestone = percent / 10 > lastProgressBucket;
                            lastProgressBucket = percent / 10;
                            PostToUi(delegate
                            {
                                SetTransferProgress(percent);
                                if (percent == 100) CompleteStage(UpgradeStage.Transfer, observed);
                                if (milestone)
                                    ReportResult("包传输进度：" + percent + "%", false);
                            });
                        }
                        try { connection.EndPackage(task, operationTimeout); }
                        catch (LupDeviceException) { throw; }
                        catch (InvalidDataException) { throw; }
                        catch (Exception)
                        {
                            CloseConnection(connection);
                            if (shuttingDown) return;
                            Lup1Connection recovery = null;
                            byte recovered;
                            try
                            {
                                recovery = Connect(address, port, queryTimeout, binding);
                                recovered = recovery.QueryTask(task, queryTimeout);
                            }
                            catch (Exception recoveryError)
                            {
                                CloseConnection(recovery);
                                KeepUnconfirmedEnd(observed, recoveryError.Message);
                                return;
                            }
                            using (recovery)
                            {
                                if (recovered == 4)
                                {
                                    CloseConnection(recovery);
                                    PostToUi(delegate { Finish("设备报告本次任务失败。", true); });
                                    return;
                                }
                                if (recovered == 0)
                                {
                                    CloseConnection(recovery);
                                    KeepUnconfirmedEnd(observed, "设备仍在接收，无法确认校验结果");
                                    return;
                                }
                                ReportAccepted(observed);
                                ObserveTask(observed, recovery, recovered, queryTimeout, waitTimeout);
                            }
                            return;
                        }
                        ReportAccepted(observed);
                        ObserveTask(observed, connection, -1, queryTimeout, waitTimeout);
                    }
                }
                catch (Exception ex) { PostToUi(delegate { Finish(ex.Message, true); }); }
            });
        }

        private static string[] DroppedFiles(DragEventArgs e)
        {
            return e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
        }

        private static bool IsBin(string path)
        {
            return !String.IsNullOrWhiteSpace(path) && File.Exists(path) &&
                String.Equals(Path.GetExtension(path), ".bin", StringComparison.OrdinalIgnoreCase);
        }

        private static void PackageDragEnter(object sender, DragEventArgs e)
        {
            string[] files = DroppedFiles(e);
            e.Effect = files != null && files.Length == 1 && IsBin(files[0]) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void PackageDragDrop(object sender, DragEventArgs e)
        {
            if (busy) return;
            string[] files = DroppedFiles(e);
            if (files == null || files.Length != 1) { SetError("请选择一个 BIN 文件。"); return; }
            SelectPackage(files[0]);
        }

        private void SetError(string text)
        {
            SetError(text, true);
        }

        private void SetError(string text, bool report)
        {
            selectionRevision++;
            candidateValid = false;
            UpdateStart();
            packageInfo.ForeColor = UiColors.Error;
            SetInfo(text);
            if (report) ReportResult("升级文件：" + text, true);
        }

        private void SetInfo(string text)
        {
            packageInfo.Text = text;
            tooltips.SetToolTip(packageInfo, text);
        }

        private void DisplayReport(PackageReport report)
        {
            StringBuilder info = new StringBuilder();
            foreach (FirmwareEntry entry in report.Entries)
            {
                if (info.Length > 0) info.Append("\r\n");
                info.Append(Packager.DisplayName(entry.Type)).Append("    ").Append(entry.Version);
            }
            packageInfo.ForeColor = UiColors.Ink;
            SetInfo(info.ToString());
            candidateValid = true;
            UpdateStart();
        }

        internal void UseGeneratedPackage(string path, PackageReport report)
        {
            if (busy)
            {
                pendingGeneratedPath = path;
                return;
            }
            selectionRevision++;
            packagePath.Text = path;
            DisplayReport(report);
        }

        private void SelectPackage(string path)
        {
            selectionRevision++;
            candidateValid = false;
            UpdateStart();
            try
            {
                if (!IsBin(path)) { SetError("请选择一个存在的 BIN 文件。"); return; }
                string fullPath = Path.GetFullPath(path);
                packagePath.Text = fullPath;
                int revision = ++selectionRevision;
                packageInfo.ForeColor = UiColors.Muted;
                SetInfo("正在校验联合包。");
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        PackageReport report = Packager.VerifyFile(fullPath);
                        PostToUi(delegate
                        {
                            if (revision == selectionRevision)
                            {
                                DisplayReport(report);
                                ReportResult("已选择升级文件：" + fullPath, false);
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        string message = "已选择 BIN，无法识别或校验为本工具的联合包：" + ex.Message;
                        PostToUi(delegate
                        {
                            if (revision == selectionRevision) SetError(message);
                        });
                    }
                });
            }
            catch (Exception ex) { SetError("无法读取所选文件：" + ex.Message); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { ShutdownClient(); tooltips.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

