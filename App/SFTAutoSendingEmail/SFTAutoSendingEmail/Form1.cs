using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.IO;
using System.Collections.Generic;
using MaterialSkin;
using MaterialSkin.Controls;
using System.Linq;
using System.ComponentModel;

namespace AutoEmailer
{
    public partial class Form1 : MaterialForm
    {
        private ProfileManager _profileManager = null!;
        private BindingList<RptProfile> _profilesBinding = null!;

        private MaterialTextBox txtInputFolder = null!;
        private MaterialTextBox txtOutputFolder = null!;
        private MaterialComboBox cmbDispatchMode = null!;
        private MaterialTextBox txtTestRedirectEmail = null!;
        private Label lblDispatchBanner = null!;
        private bool _isLoadingSettings;
        private DispatchMode _lastDispatchMode = DispatchMode.Live;
        private MaterialButton btnStart = null!;
        private MaterialButton btnStop = null!;
        private RichTextBox rtbLogs = null!;
        
        private ListBox lstProfiles = null!;
        private MaterialButton btnAddProfile = null!;
        private MaterialButton btnDuplicateProfile = null!;
        private MaterialButton btnDeleteProfile = null!;
        private RptProfile? _activeProfile;
        private bool _isPopulatingForm;
        private bool _hasUnsavedChanges;
        
        private MaterialTextBox txtProfileId = null!;
        private MaterialComboBox cmbTransportMode = null!;
        private Label lblTransportHint = null!;
        private MaterialTextBox txtCC = null!;
        private MaterialTextBox txtBCC = null!;
        private MaterialTextBox txtHost = null!;
        private MaterialTextBox txtPort = null!;
        private MaterialTextBox txtUsername = null!;
        private MaterialTextBox txtPassword = null!;
        private MaterialSwitch chkUseSsl = null!;
        private MaterialComboBox cmbCertMode = null!;
        private MaterialTextBox txtThumbprint = null!;
        private MaterialButton btnFetchCert = null!;
        private MaterialTextBox txtTenantId = null!;
        private MaterialTextBox txtClientId = null!;
        private MaterialTextBox txtClientSecret = null!;
        private MaterialTextBox txtGraphSenderUser = null!;
        private MaterialCheckbox chkEnableEncryption = null!;
        private readonly MsalOAuthTokenProvider _oauthTokenProvider = new();
        private MaterialTextBox txtSubject = null!;
        private SplitContainer splitProfiles = null!;
        private Panel pnlProfileDetails = null!;
        private TableLayoutPanel detailsGrid = null!;
        private int _templateRowIndex;
        private MaterialTextBox txtFromName = null!;
        private MaterialTextBox txtFromAddress = null!;
        private TextBox rtbHtmlTemplate = null!;
        
        private MaterialButton btnTestConnection = null!;
        private MaterialButton btnSaveProfiles = null!;
        private WebBrowser webPreview = null!;
        private MaterialTextBox txtStaticAttachment = null!;
        private MaterialButton btnBrowseStaticAttachment = null!;
        
        // Log Dashboard Controls
        private MaterialComboBox cmbLogDates = null!;
        private DataGridView dgvLogs = null!;
        private MaterialTextBox txtFilterEmail = null!;
        private MaterialTextBox txtFilterLevel = null!;
        private MaterialButton btnLoadLogs = null!;

        private Label lblLicenseStatus = null!;
        private Label lblLicenseDetails = null!;
        private MaterialButton btnUploadLicense = null!;

        private MaterialTabControl tabControl = null!;
        private Label lblServiceStatus = null!;
        private System.Windows.Forms.Timer _statusTimer = null!;

        public Form1()
        {
            _profileManager = new ProfileManager();
            List<RptProfile> loaded;
            try
            {
                loaded = _profileManager.LoadProfiles();
            }
            catch (Exception ex)
            {
                loaded = new List<RptProfile>();
                MessageBox.Show(
                    $"Failed to load profiles.json:\n\n{ex.Message}\n\nEngine startup will remain blocked until valid profiles are configured and saved.",
                    "Profile Configuration Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            _profilesBinding = new BindingList<RptProfile>(loaded);

            InitializeComponent();
            this.Text = "HIPO Docs";
            LoadSettings();
            this.FormClosing += Form1_FormClosing;

            var materialSkinManager = MaterialSkinManager.Instance;
            materialSkinManager.AddFormToManage(this);
            materialSkinManager.ColorScheme = new ColorScheme(Primary.BlueGrey800, Primary.BlueGrey900, Primary.BlueGrey500, Accent.LightBlue400, TextShade.WHITE);
            
            if (AppResources.AppIcon != null)
            {
                this.Icon = AppResources.AppIcon;
            }

            var initLic = LicenseValidator.TryValidate();
            if (!initLic.IsValid)
            {
                SystemStateManager.SetCommand("STOP");
                UpdateEngineStatusUI("LICENSE_INVALID", true, 0);
            }
            else
            {
                var curInitState = SystemStateManager.GetState();
                bool curInitOffline = !SystemStateManager.IsWorkerOnline(curInitState);
                UpdateEngineStatusUI(curInitState.CurrentStatus, curInitOffline, curInitState.WorkerPid);
            }
        }

        // ---------- Responsive layout helpers ----------
        private static readonly Font BodyFont = new Font("Segoe UI", 10F);

        private static TableLayoutPanel NewGrid(params float[] colPercents)
        {
            var g = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = colPercents.Length,
                Padding = new Padding(10),
                Margin = new Padding(0)
            };
            foreach (var p in colPercents)
                g.ColumnStyles.Add(p <= 0 ? new ColumnStyle(SizeType.AutoSize) : new ColumnStyle(SizeType.Percent, p));
            return g;
        }

        private static int AddRow(TableLayoutPanel g, SizeType type = SizeType.AutoSize, float height = 0)
        {
            g.RowStyles.Add(type == SizeType.AutoSize ? new RowStyle(SizeType.AutoSize) : new RowStyle(type, height));
            g.RowCount = g.RowStyles.Count;
            return g.RowCount - 1;
        }

        private static Label NewLabel(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Font = BodyFont,
                Margin = new Padding(3, 8, 10, 3)
            };
        }

        private static T Stretch<T>(T c) where T : Control
        {
            c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            return c;
        }

        private static void Place(TableLayoutPanel g, Control c, int col, int row, int colSpan = 1)
        {
            g.Controls.Add(c, col, row);
            if (colSpan > 1) g.SetColumnSpan(c, colSpan);
        }

        private static FlowLayoutPanel NewFlow()
        {
            return new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0)
            };
        }

        private void InitializeComponent()
        {
            this.SuspendLayout();
            this.AutoScaleDimensions = new SizeF(96F, 96F);
            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.Text = "HIPO Docs - Dynamic Email Engine";
            this.Size = new Size(1100, 750);
            this.MinimumSize = new Size(900, 600);
            this.StartPosition = FormStartPosition.CenterScreen;

            tabControl = new MaterialTabControl { Dock = DockStyle.Fill };
            this.DrawerTabControl = tabControl;

            // ================= TAB 1: DASHBOARD =================
            var tabDashboard = new TabPage("Dashboard") { BackColor = Color.White };
            var dash = NewGrid(0, 100);
            dash.BackColor = Color.White;

            lblDispatchBanner = new Label
            {
                Text = "",
                AutoSize = false,
                Height = 32,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.ForestGreen,
                Margin = new Padding(0, 0, 0, 8)
            };

            txtInputFolder = Stretch(new MaterialTextBox { Hint = "Input folder path (required — incoming Sage X3 PDFs)" });
            txtOutputFolder = Stretch(new MaterialTextBox { Hint = "Output / Archive / Skipped / Failed folder path (required)" });

            cmbDispatchMode = Stretch(new MaterialComboBox { Hint = "Dispatch Mode" });
            cmbDispatchMode.Items.AddRange(new object[]
            {
                "DRY RUN (Validate only — no emails sent)",
                "TEST REDIRECT (Redirect all emails to Test Email)",
                "LIVE (Production — sends to real recipients)"
            });
            cmbDispatchMode.SelectedIndex = (int)DispatchMode.Live;
            cmbDispatchMode.SelectedIndexChanged += CmbDispatchMode_SelectedIndexChanged;

            txtTestRedirectEmail = Stretch(new MaterialTextBox { Hint = "Test Redirect Email (used when Dispatch Mode = TEST REDIRECT)" });
            txtTestRedirectEmail.TextChanged += (s, e) =>
            {
                if (_isLoadingSettings) return;
                var mode = GetSelectedDispatchMode();
                SystemStateManager.SaveDispatchSettings(mode, txtTestRedirectEmail.Text.Trim());
                UpdateDispatchModeBanner(mode);
            };

            int r = AddRow(dash);
            Place(dash, lblDispatchBanner, 0, r, 2);
            r = AddRow(dash);
            Place(dash, NewLabel("Input Folder (X3 Output):"), 0, r);
            Place(dash, txtInputFolder, 1, r);
            r = AddRow(dash);
            Place(dash, NewLabel("Output/Archive Folder:"), 0, r);
            Place(dash, txtOutputFolder, 1, r);
            r = AddRow(dash);
            Place(dash, NewLabel("Dispatch Mode:"), 0, r);
            Place(dash, cmbDispatchMode, 1, r);
            r = AddRow(dash);
            Place(dash, NewLabel("Test Redirect Email:"), 0, r);
            Place(dash, txtTestRedirectEmail, 1, r);

            btnStart = new MaterialButton { Text = "Start Engine", AutoSize = true };
            btnStart.Click += BtnStart_Click;
            btnStop = new MaterialButton { Text = "Stop Engine", AutoSize = true };
            btnStop.Click += BtnStop_Click;
            var btnOpenLogs = new MaterialButton { Text = "Open Logs Folder", AutoSize = true };
            btnOpenLogs.Click += (s, e) =>
            {
                try
                {
                    string logDir = AppPaths.LogsDirectory;
                    if (!Directory.Exists(logDir)) Directory.CreateDirectory(logDir);
                    Process.Start(new ProcessStartInfo { FileName = logDir, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Unable to open logs directory: {ex.Message}", "Logs Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            lblServiceStatus = new Label
            {
                Text = "SERVICE STATUS UNKNOWN",
                AutoSize = true,
                Font = new Font("Segoe UI", 12, FontStyle.Bold),
                Margin = new Padding(15, 14, 3, 3)
            };
            var dashButtons = NewFlow();
            dashButtons.Controls.AddRange(new Control[] { btnStart, btnStop, btnOpenLogs, lblServiceStatus });
            r = AddRow(dash);
            Place(dash, dashButtons, 0, r, 2);

            r = AddRow(dash);
            Place(dash, NewLabel("Processing Logs:"), 0, r, 2);

            rtbLogs = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.WhiteSmoke, Font = new Font("Consolas", 9.5F) };
            r = AddRow(dash, SizeType.Percent, 100);
            Place(dash, rtbLogs, 0, r, 2);

            tabDashboard.Controls.Add(dash);

            _statusTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _statusTimer.Tick += StatusTimer_Tick;
            _statusTimer.Start();

            // ================= TAB 2: PROFILES =================
            var tabProfiles = new TabPage("RPT Profiles") { BackColor = Color.White };
            var profRoot = NewGrid(100);
            profRoot.BackColor = Color.White;

            r = AddRow(profRoot);
            Place(profRoot, NewLabel("Manage RPT profiles. Profile ID MUST start with the Sage X3 Site code followed by '-' (e.g. ML01-INV-FRA)."), 0, r);

            splitProfiles = new SplitContainer
            {
                Dock = DockStyle.Fill,
                FixedPanel = FixedPanel.Panel1,
                IsSplitterFixed = false,
                BorderStyle = BorderStyle.FixedSingle
            };

            lstProfiles = new ListBox { Dock = DockStyle.Fill, DataSource = _profilesBinding, DisplayMember = "Id", Font = new Font("Segoe UI", 11), IntegralHeight = false };
            lstProfiles.SelectedIndexChanged += LstProfiles_SelectedIndexChanged;

            btnAddProfile = Stretch(new MaterialButton { Text = "Add Profile", AutoSize = false, Height = 36 });
            btnAddProfile.Click += BtnAddProfile_Click;
            btnDuplicateProfile = Stretch(new MaterialButton { Text = "Duplicate", AutoSize = false, Height = 36 });
            btnDuplicateProfile.Click += BtnDuplicateProfile_Click;
            btnDeleteProfile = Stretch(new MaterialButton { Text = "Delete Profile", AutoSize = false, Height = 36 });
            btnDeleteProfile.Click += BtnDeleteProfile_Click;

            var listButtons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = new Padding(4) };
            listButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddRow(listButtons); AddRow(listButtons); AddRow(listButtons);
            listButtons.Controls.Add(btnAddProfile, 0, 0);
            listButtons.Controls.Add(btnDuplicateProfile, 0, 1);
            listButtons.Controls.Add(btnDeleteProfile, 0, 2);

            splitProfiles.Panel1.Controls.Add(lstProfiles);
            splitProfiles.Panel1.Controls.Add(listButtons);

            // Details: scrollable host + auto-height 2-column grid
            pnlProfileDetails = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            detailsGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                Padding = new Padding(8)
            };
            detailsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            detailsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            txtProfileId = Stretch(new MaterialTextBox { Hint = "Profile ID" });
            cmbTransportMode = Stretch(new MaterialComboBox { Hint = "Email Delivery / Auth Mode" });
            cmbTransportMode.Items.AddRange(new object[]
            {
                "SMTP (Basic / Anonymous Relay)",
                "SMTP AUTH with OAuth 2.0 (Microsoft 365)",
                "Microsoft Graph API (OAuth 2.0 - Recommended)"
            });
            cmbTransportMode.SelectedIndex = 0;
            cmbTransportMode.SelectedIndexChanged += (s, e) => OnTransportModeChanged();

            lblTransportHint = NewLabel("");
            lblTransportHint.ForeColor = Color.DimGray;
            lblTransportHint.Font = new Font("Segoe UI", 9F, FontStyle.Italic);

            txtSubject = Stretch(new MaterialTextBox { Hint = "Email Subject  (e.g. {ProfileId} - {Date})", MaxLength = 500 });
            txtSubject.MaxLength = 500;
            txtFromName = Stretch(new MaterialTextBox { Hint = "From Name" });
            txtFromAddress = Stretch(new MaterialTextBox { Hint = "From Address" });
            txtHost = Stretch(new MaterialTextBox { Hint = "SMTP Host" });
            txtPort = Stretch(new MaterialTextBox { Hint = "SMTP Port" });
            txtUsername = Stretch(new MaterialTextBox { Hint = "SMTP Username" });
            txtPassword = Stretch(new MaterialTextBox { Hint = "SMTP Password", Password = true });
            chkUseSsl = new MaterialSwitch { Text = "Use SSL (STARTTLS)", AutoSize = true, Anchor = AnchorStyles.Left };
            chkEnableEncryption = new MaterialCheckbox { Text = "Enable PDF Encryption", AutoSize = true, Anchor = AnchorStyles.Left };

            cmbCertMode = Stretch(new MaterialComboBox { Hint = "Certificate Trust" });
            cmbCertMode.Items.AddRange(new object[] { "System (Windows store)", "Pinned thumbprint", "Allow untrusted (insecure)" });
            cmbCertMode.SelectedIndex = 0;
            cmbCertMode.SelectedIndexChanged += (s, e) => UpdateTransportFieldStates();
            btnFetchCert = new MaterialButton { Text = "Fetch & Trust", AutoSize = true, Anchor = AnchorStyles.Left };
            btnFetchCert.Click += BtnFetchCert_Click;
            txtThumbprint = Stretch(new MaterialTextBox { Hint = "Pinned SHA-256 thumbprint" });

            txtTenantId = Stretch(new MaterialTextBox { Hint = "Microsoft Entra Tenant ID (Directory ID)" });
            txtClientId = Stretch(new MaterialTextBox { Hint = "Microsoft Entra Client ID (Application ID)" });
            txtClientSecret = Stretch(new MaterialTextBox { Hint = "Microsoft Entra Client Secret", Password = true });
            txtGraphSenderUser = Stretch(new MaterialTextBox { Hint = "Graph Sender Mailbox (optional — defaults to From Address)" });

            txtCC = Stretch(new MaterialTextBox { Hint = "CC Emails (; separated)" });
            txtBCC = Stretch(new MaterialTextBox { Hint = "BCC Emails (; separated)" });

            txtStaticAttachment = Stretch(new MaterialTextBox { Hint = "Static Attachment (PDF)" });
            btnBrowseStaticAttachment = new MaterialButton { Text = "Browse", AutoSize = true, Anchor = AnchorStyles.Left };
            btnBrowseStaticAttachment.Click += (s, e) => {
                using (var ofd = new OpenFileDialog { Filter = "PDF Files|*.pdf", Title = "Select Static Attachment" })
                {
                    if (ofd.ShowDialog() == DialogResult.OK)
                        txtStaticAttachment.Text = ofd.FileName;
                }
            };

            // Section 1: Server & System Configuration
            // Row: ID
            r = AddRow(detailsGrid); Place(detailsGrid, txtProfileId, 0, r, 2);
            // Row: Transport Mode Selector + live hint
            r = AddRow(detailsGrid); Place(detailsGrid, cmbTransportMode, 0, r, 2);
            r = AddRow(detailsGrid); Place(detailsGrid, lblTransportHint, 0, r, 2);
            // Row: Server
            r = AddRow(detailsGrid); Place(detailsGrid, txtHost, 0, r); Place(detailsGrid, txtPort, 1, r);
            // Row: Auth
            r = AddRow(detailsGrid); Place(detailsGrid, txtUsername, 0, r); Place(detailsGrid, txtPassword, 1, r);
            // Row: Toggles
            r = AddRow(detailsGrid); Place(detailsGrid, chkUseSsl, 0, r); Place(detailsGrid, chkEnableEncryption, 1, r);

            // Row: Cert trust (combo + button) | thumbprint
            var certCell = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0) };
            certCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            certCell.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            AddRow(certCell);
            certCell.Controls.Add(cmbCertMode, 0, 0);
            certCell.Controls.Add(btnFetchCert, 1, 0);
            r = AddRow(detailsGrid); Place(detailsGrid, certCell, 0, r); Place(detailsGrid, txtThumbprint, 1, r);

            // Row: Entra ID OAuth 2.0 / Microsoft Graph settings
            r = AddRow(detailsGrid); Place(detailsGrid, txtTenantId, 0, r); Place(detailsGrid, txtClientId, 1, r);
            r = AddRow(detailsGrid); Place(detailsGrid, txtClientSecret, 0, r); Place(detailsGrid, txtGraphSenderUser, 1, r);

            // Section 2: Email Sender & Recipients
            // Row: Sender
            r = AddRow(detailsGrid); Place(detailsGrid, txtFromName, 0, r); Place(detailsGrid, txtFromAddress, 1, r);
            // Row: CC / BCC
            r = AddRow(detailsGrid); Place(detailsGrid, txtCC, 0, r); Place(detailsGrid, txtBCC, 1, r);

            // Section 3: Email Content & Composition
            // Row: Static attachment (fill) + Browse
            var attachCell = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0) };
            attachCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            attachCell.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            AddRow(attachCell);
            attachCell.Controls.Add(txtStaticAttachment, 0, 0);
            attachCell.Controls.Add(btnBrowseStaticAttachment, 1, 0);
            r = AddRow(detailsGrid); Place(detailsGrid, attachCell, 0, r, 2);

            // Row: Email Subject (moved down near content)
            r = AddRow(detailsGrid); Place(detailsGrid, txtSubject, 0, r, 2);

            // Row: placeholder help (wraps)
            var lblPlaceholders = NewLabel("Tokens (Subject & HTML): {CompanyName}, {DocumentNumber}, {FileName}, {ProfileId}, {CustomerEmail}, {Date}, {DocCount}, {FromName}, and any custom PDF tags (e.g. {BALANCE}).");
            lblPlaceholders.ForeColor = Color.DimGray;
            lblPlaceholders.Font = new Font("Segoe UI", 9F, FontStyle.Italic);
            r = AddRow(detailsGrid); Place(detailsGrid, lblPlaceholders, 0, r, 2);

            // Row: template headers
            r = AddRow(detailsGrid);
            Place(detailsGrid, NewLabel("HTML Template:"), 0, r);
            Place(detailsGrid, NewLabel("Preview:"), 1, r);

            // Row: template editor + preview (height grows with the window, min 240px)
            rtbHtmlTemplate = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9.5F) };
            webPreview = new WebBrowser { Dock = DockStyle.Fill, MinimumSize = new Size(20, 20) };
            _templateRowIndex = AddRow(detailsGrid, SizeType.Absolute, TemplateRowMinHeight);
            Place(detailsGrid, rtbHtmlTemplate, 0, _templateRowIndex);
            Place(detailsGrid, webPreview, 1, _templateRowIndex);

            rtbHtmlTemplate.TextChanged += (s, e) => {
                if (webPreview.Document != null)
                {
                    webPreview.Document.OpenNew(true);
                    webPreview.Document.Write(rtbHtmlTemplate.Text);
                }
                else
                {
                    webPreview.DocumentText = rtbHtmlTemplate.Text;
                }
            };

            pnlProfileDetails.Controls.Add(detailsGrid);
            pnlProfileDetails.Resize += (s, e) => FitTemplateRow();
            splitProfiles.Panel2.Controls.Add(pnlProfileDetails);

            r = AddRow(profRoot, SizeType.Percent, 100);
            Place(profRoot, splitProfiles, 0, r);

            btnTestConnection = new MaterialButton { Text = "Test Email Connection", AutoSize = true };
            btnTestConnection.Click += BtnTestConnection_Click;
            btnSaveProfiles = new MaterialButton { Text = "Save Profiles", AutoSize = true };
            btnSaveProfiles.Click += BtnSaveProfiles_Click;
            var profButtons = NewFlow();
            profButtons.Controls.AddRange(new Control[] { btnTestConnection, btnSaveProfiles });
            r = AddRow(profRoot);
            Place(profRoot, profButtons, 0, r);

            tabProfiles.Controls.Add(profRoot);
            WireUpDirtyTracking();
            UpdateTransportFieldStates();

            // ================= TAB 3: LOG DASHBOARD =================
            var tabLogDashboard = new TabPage("Log Dashboard") { BackColor = Color.White };
            var logRoot = NewGrid(100);
            logRoot.BackColor = Color.White;

            cmbLogDates = Stretch(new MaterialComboBox { Hint = "Date" });
            btnLoadLogs = new MaterialButton { Text = "Load Logs", AutoSize = true, Anchor = AnchorStyles.Left };
            btnLoadLogs.Click += BtnLoadLogs_Click;
            txtFilterEmail = Stretch(new MaterialTextBox { Hint = "Message / Email" });
            txtFilterEmail.TextChanged += FilterLogs;
            txtFilterLevel = Stretch(new MaterialTextBox { Hint = "Level" });
            txtFilterLevel.TextChanged += FilterLogs;

            // Filter bar: label | combo | button | label | filter | label | level
            var filterBar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 7, Margin = new Padding(0) };
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            AddRow(filterBar);
            var lblDate = NewLabel("Select Date:"); lblDate.Anchor = AnchorStyles.Left;
            var lblFEmail = NewLabel("Filter Message/Email:"); lblFEmail.Anchor = AnchorStyles.Left;
            var lblFLevel = NewLabel("Filter Level:"); lblFLevel.Anchor = AnchorStyles.Left;
            filterBar.Controls.Add(lblDate, 0, 0);
            filterBar.Controls.Add(cmbLogDates, 1, 0);
            filterBar.Controls.Add(btnLoadLogs, 2, 0);
            filterBar.Controls.Add(lblFEmail, 3, 0);
            filterBar.Controls.Add(txtFilterEmail, 4, 0);
            filterBar.Controls.Add(lblFLevel, 5, 0);
            filterBar.Controls.Add(txtFilterLevel, 6, 0);
            r = AddRow(logRoot);
            Place(logRoot, filterBar, 0, r);

            dgvLogs = new DataGridView
            {
                Dock = DockStyle.Fill,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White,
                Font = BodyFont
            };
            dgvLogs.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            r = AddRow(logRoot, SizeType.Percent, 100);
            Place(logRoot, dgvLogs, 0, r);

            tabLogDashboard.Controls.Add(logRoot);

            // ================= TAB 4: LICENSING =================
            var tabLicensing = new TabPage("Licensing") { BackColor = Color.White };
            var licRoot = NewGrid(100);
            licRoot.BackColor = Color.White;
            licRoot.Padding = new Padding(20);

            lblLicenseStatus = NewLabel("");
            lblLicenseStatus.Font = new Font("Segoe UI", 16, FontStyle.Bold);
            lblLicenseDetails = NewLabel("");
            lblLicenseDetails.Font = new Font("Segoe UI", 11);
            lblLicenseDetails.Margin = new Padding(3, 12, 3, 12);

            btnUploadLicense = new MaterialButton { Text = "Upload License File (.key / .lic)", AutoSize = true, Anchor = AnchorStyles.Left };
            btnUploadLicense.Click += BtnUploadLicense_Click;

            r = AddRow(licRoot); Place(licRoot, lblLicenseStatus, 0, r);
            r = AddRow(licRoot); Place(licRoot, lblLicenseDetails, 0, r);
            r = AddRow(licRoot); Place(licRoot, btnUploadLicense, 0, r);
            AddRow(licRoot, SizeType.Percent, 100); // filler

            tabLicensing.Controls.Add(licRoot);
            UpdateLicenseStatus();

            // ================= Assemble =================
            tabControl.TabPages.Add(tabDashboard);
            tabControl.TabPages.Add(tabProfiles);
            tabControl.TabPages.Add(tabLogDashboard);
            tabControl.TabPages.Add(tabLicensing);

            this.Controls.Add(tabControl);

            // SplitContainer sizes can only be applied safely once it has a real size
            this.Shown += (s, e) =>
            {
                try
                {
                    splitProfiles.Panel1MinSize = 180;
                    splitProfiles.Panel2MinSize = 380;
                    splitProfiles.SplitterDistance = 220;
                }
                catch (InvalidOperationException) { /* window too small; keep defaults */ }
                FitTemplateRow();
            };

            this.ResumeLayout(false);
            this.PerformLayout();

            LoadLogDates();
        }

        private const int TemplateRowMinHeight = 240;

        /// <summary>
        /// Lets the HTML template/preview row absorb any spare vertical space in the
        /// profile details pane, while never shrinking below TemplateRowMinHeight
        /// (the pane scrolls instead).
        /// </summary>
        private void FitTemplateRow()
        {
            if (detailsGrid == null || pnlProfileDetails == null) return;
            var rowStyle = detailsGrid.RowStyles[_templateRowIndex];
            int otherRows = detailsGrid.Height - (int)rowStyle.Height;
            int available = pnlProfileDetails.ClientSize.Height - otherRows - 2;
            int target = Math.Max(TemplateRowMinHeight, available);
            if (Math.Abs(target - (int)rowStyle.Height) > 1)
            {
                rowStyle.Height = target;
            }
        }

        private List<LogEntry> _currentLogs = new List<LogEntry>();

        private void LoadLogDates()
        {
            cmbLogDates.Items.Clear();
            string logDir = AppPaths.LogsDirectory;
            if (Directory.Exists(logDir))
            {
                var files = Directory.GetFiles(logDir, "log_*.json")
                                     .Select(Path.GetFileNameWithoutExtension)
                                     .Where(f => !string.IsNullOrEmpty(f))
                                     .Select(f => f!.Replace("log_", ""))
                                     .OrderByDescending(d => d);
                foreach (var date in files)
                {
                    cmbLogDates.Items.Add(date);
                }
                if (cmbLogDates.Items.Count > 0)
                {
                    cmbLogDates.SelectedIndex = 0;
                }
            }
        }

        private void BtnLoadLogs_Click(object? sender, EventArgs e)
        {
            if (cmbLogDates.SelectedItem == null) return;
            string dateStr = cmbLogDates.SelectedItem?.ToString() ?? "";
            string logFile = Path.Combine(AppPaths.LogsDirectory, $"log_{dateStr}.json");
            
            if (File.Exists(logFile))
            {
                try
                {
                    string content = File.ReadAllText(logFile);
                    _currentLogs = System.Text.Json.JsonSerializer.Deserialize<List<LogEntry>>(content) ?? new List<LogEntry>();
                    DisplayLogs(_currentLogs);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error loading logs: {ex.Message}");
                }
            }
            else
            {
                _currentLogs.Clear();
                DisplayLogs(_currentLogs);
            }
        }

        private void FilterLogs(object? sender, EventArgs e)
        {
            var filtered = _currentLogs.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(txtFilterEmail.Text))
            {
                string term = txtFilterEmail.Text.Trim();
                filtered = filtered.Where(l => 
                    (l.Message != null && l.Message.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.Recipient != null && l.Recipient.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.DocumentNumber != null && l.DocumentNumber.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.Profile != null && l.Profile.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }
            if (!string.IsNullOrWhiteSpace(txtFilterLevel.Text))
            {
                string term = txtFilterLevel.Text.Trim();
                filtered = filtered.Where(l => 
                    (l.Level != null && l.Level.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.Stage != null && l.Stage.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.Status != null && l.Status.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (l.ErrorCode != null && l.ErrorCode.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }
            DisplayLogs(filtered.ToList());
        }

        private void DisplayLogs(List<LogEntry> logs)
        {
            dgvLogs.DataSource = null;
            // Most recent log entry at the top (Row 0)
            dgvLogs.DataSource = logs.AsEnumerable().Reverse().ToList();
        }

        private void LstProfiles_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (_isPopulatingForm) return;

            // 1. Flush any live changes from the current editing form to the previous active profile in memory
            if (_activeProfile != null)
            {
                SyncFormToActiveProfile();
                _isPopulatingForm = true;
                _profilesBinding.ResetBindings();
                _isPopulatingForm = false;
            }

            // 2. Load the newly selected profile
            if (lstProfiles.SelectedItem is RptProfile p)
            {
                _isPopulatingForm = true;
                _activeProfile = p;

                txtProfileId.Text = p.Id;
                cmbTransportMode.SelectedIndex = Math.Clamp((int)p.SmtpConfig.TransportMode, 0, cmbTransportMode.Items.Count - 1);
                txtSubject.Text = p.SubjectTemplate ?? "";
                txtCC.Text = p.CC;
                txtBCC.Text = p.BCC;
                txtHost.Text = p.SmtpConfig.Host;
                txtPort.Text = p.SmtpConfig.Port.ToString();
                txtUsername.Text = p.SmtpConfig.Username;
                txtPassword.Text = p.SmtpConfig.Password;
                chkUseSsl.Checked = p.SmtpConfig.UseSsl;
                cmbCertMode.SelectedIndex = (int)p.SmtpConfig.CertTrustMode;
                txtThumbprint.Text = p.SmtpConfig.PinnedThumbprint ?? "";
                txtTenantId.Text = p.SmtpConfig.OAuthTenantId ?? "";
                txtClientId.Text = p.SmtpConfig.OAuthClientId ?? "";
                txtClientSecret.Text = p.SmtpConfig.OAuthClientSecret ?? "";
                txtGraphSenderUser.Text = p.SmtpConfig.GraphSenderUser ?? "";
                chkEnableEncryption.Checked = p.EnableEncryption;
                txtFromName.Text = p.SmtpConfig.FromName;
                txtFromAddress.Text = p.SmtpConfig.FromAddress;
                txtStaticAttachment.Text = p.StaticAttachmentPath;
                rtbHtmlTemplate.Text = p.HtmlTemplate;

                UpdateTransportFieldStates();
                _isPopulatingForm = false;
            }
        }

        private void BtnAddProfile_Click(object? sender, EventArgs e)
        {
            SyncFormToActiveProfile();

            string newId = GenerateUniqueProfileId("SITE-NEW");
            var newProfile = new RptProfile
            {
                Id = newId,
                SubjectTemplate = "Document {DocumentNumber} - {CompanyName}",
                HtmlTemplate = "<h1>Document {DocumentNumber}</h1><p>Dear {CompanyName},</p><p>Please find attached your document.</p>",
                SmtpConfig = new SmtpConfig { Port = 25, FromName = "", FromAddress = "" }
            };
            _profilesBinding.Add(newProfile);
            lstProfiles.SelectedItem = newProfile;
            txtProfileId.Focus();
            _hasUnsavedChanges = true;
        }

        private void BtnDuplicateProfile_Click(object? sender, EventArgs e)
        {
            SyncFormToActiveProfile();

            if (lstProfiles.SelectedItem is RptProfile selected)
            {
                string baseId = string.IsNullOrWhiteSpace(selected.Id) ? "SITE-PROFILE" : selected.Id.Trim();
                string newId = GenerateUniqueProfileId(baseId + "_COPY");
                var duplicate = CloneProfile(selected, newId);

                _profilesBinding.Add(duplicate);
                lstProfiles.SelectedItem = duplicate;
                txtProfileId.Focus();
                _hasUnsavedChanges = true;

                MessageBox.Show(
                    "Profile duplicated.\n\nFor safety, 'From Name' and 'From Address' were cleared — please set the exact Site prefix ID and sender details before saving.",
                    "Profile Duplicated", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show("Please select a profile to duplicate.", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void BtnDeleteProfile_Click(object? sender, EventArgs e)
        {
            if (lstProfiles.SelectedItem is RptProfile p)
            {
                var confirmResult = MessageBox.Show($"Are you sure you want to delete profile '{p.Id}'?", "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (confirmResult == DialogResult.Yes)
                {
                    if (_activeProfile == p)
                    {
                        _activeProfile = null;
                    }
                    _profilesBinding.Remove(p);
                    var profileList = _profilesBinding.ToList();
                    _profileManager.SaveProfiles(profileList);
                    try
                    {
                        DispatchPolicy.EnsureProfileArchiveFolders(txtOutputFolder.Text.Trim(), profileList);
                    }
                    catch { }
                    _hasUnsavedChanges = false;
                    MessageBox.Show("Profile deleted and changes saved.", "Deleted", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }

        private void SyncFormToActiveProfile()
        {
            if (_isPopulatingForm || _activeProfile == null) return;

            _activeProfile.Id = txtProfileId.Text.Trim();
            _activeProfile.SubjectTemplate = txtSubject.Text;
            _activeProfile.CC = txtCC.Text;
            _activeProfile.BCC = txtBCC.Text;
            _activeProfile.SmtpConfig.TransportMode = GetSelectedTransportMode();
            _activeProfile.SmtpConfig.Host = txtHost.Text.Trim();
            if (int.TryParse(txtPort.Text, out int port)) _activeProfile.SmtpConfig.Port = port;
            _activeProfile.SmtpConfig.Username = txtUsername.Text.Trim();
            _activeProfile.SmtpConfig.Password = txtPassword.Text;
            _activeProfile.SmtpConfig.UseSsl = _activeProfile.SmtpConfig.TransportMode == EmailTransportMode.SmtpOAuth2
                ? true
                : chkUseSsl.Checked;
            _activeProfile.SmtpConfig.CertTrustMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex);
            _activeProfile.SmtpConfig.PinnedThumbprint = txtThumbprint.Text;
            _activeProfile.SmtpConfig.OAuthTenantId = txtTenantId.Text.Trim();
            _activeProfile.SmtpConfig.OAuthClientId = txtClientId.Text.Trim();
            _activeProfile.SmtpConfig.OAuthClientSecret = txtClientSecret.Text;
            _activeProfile.SmtpConfig.GraphSenderUser = txtGraphSenderUser.Text.Trim();
            _activeProfile.EnableEncryption = chkEnableEncryption.Checked;
            _activeProfile.SmtpConfig.FromName = txtFromName.Text;
            _activeProfile.SmtpConfig.FromAddress = txtFromAddress.Text;
            _activeProfile.StaticAttachmentPath = txtStaticAttachment.Text;
            _activeProfile.HtmlTemplate = rtbHtmlTemplate.Text;
        }

        private EmailTransportMode GetSelectedTransportMode()
        {
            if (cmbTransportMode == null) return EmailTransportMode.SmtpBasic;
            return cmbTransportMode.SelectedIndex switch
            {
                1 => EmailTransportMode.SmtpOAuth2,
                2 => EmailTransportMode.MicrosoftGraph,
                _ => EmailTransportMode.SmtpBasic
            };
        }

        private void OnTransportModeChanged()
        {
            if (!_isPopulatingForm && GetSelectedTransportMode() == EmailTransportMode.SmtpOAuth2)
            {
                if (string.IsNullOrWhiteSpace(txtHost.Text))
                    txtHost.Text = "smtp.office365.com";
                if (string.IsNullOrWhiteSpace(txtPort.Text) || txtPort.Text.Trim() == "25")
                    txtPort.Text = "587";
                chkUseSsl.Checked = true;
            }

            UpdateTransportFieldStates();
        }

        /// <summary>
        /// Keeps all profile fields visible in a stable layout and greys out (Enabled = false)
        /// controls that are irrelevant to the currently selected delivery mode without clearing values.
        /// </summary>
        private void UpdateTransportFieldStates()
        {
            if (cmbTransportMode == null || txtHost == null || txtTenantId == null) return;

            var mode = GetSelectedTransportMode();
            var certMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex);
            var availability = TransportFieldAvailability.ForMode(mode, certMode);

            txtHost.Enabled = availability.HostEnabled;
            txtPort.Enabled = availability.PortEnabled;
            txtUsername.Enabled = availability.UsernameEnabled;
            txtPassword.Enabled = availability.PasswordEnabled;

            if (availability.ForceUseSslChecked && !chkUseSsl.Checked)
            {
                chkUseSsl.Checked = true;
            }
            chkUseSsl.Enabled = availability.UseSslEnabled;

            cmbCertMode.Enabled = availability.CertTrustModeEnabled;
            btnFetchCert.Enabled = availability.FetchCertEnabled;
            txtThumbprint.Enabled = availability.PinnedThumbprintEnabled;

            txtTenantId.Enabled = availability.OAuthTenantIdEnabled;
            txtClientId.Enabled = availability.OAuthClientIdEnabled;
            txtClientSecret.Enabled = availability.OAuthClientSecretEnabled;
            txtGraphSenderUser.Enabled = availability.GraphSenderUserEnabled;

            lblTransportHint.Text = availability.HintText;
        }

        private string GenerateUniqueProfileId(string baseName)
        {
            string candidate = baseName;
            int counter = 2;
            var existingIds = new HashSet<string>(_profilesBinding.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
            while (existingIds.Contains(candidate))
            {
                candidate = $"{baseName}_{counter}";
                counter++;
            }
            return candidate;
        }

        private static RptProfile CloneProfile(RptProfile source, string newId)
        {
            var smtpCopy = source.SmtpConfig.Clone();
            // Clear sender identity on duplicate so another company's sender is never silently inherited
            smtpCopy.FromName = "";
            smtpCopy.FromAddress = "";
            smtpCopy.GraphSenderUser = "";

            return new RptProfile
            {
                Id = newId,
                SubjectTemplate = source.SubjectTemplate,
                HtmlTemplate = source.HtmlTemplate,
                CC = source.CC,
                BCC = source.BCC,
                StaticAttachmentPath = source.StaticAttachmentPath,
                EnableEncryption = source.EnableEncryption,
                SmtpConfig = smtpCopy
            };
        }

        private SmtpConfig BuildTrustConfigFromForm()
        {
            return new SmtpConfig
            {
                CertTrustMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex),
                PinnedThumbprint = txtThumbprint.Text
            };
        }

        private void BtnFetchCert_Click(object? sender, EventArgs e)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(txtHost.Text))
                {
                    MessageBox.Show("Please enter an SMTP Host first.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!int.TryParse(txtPort.Text, out int port) || port < 1 || port > 65535)
                {
                    MessageBox.Show("Please enter a valid SMTP Port (1 - 65535).", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                var info = SmtpCertValidator.FetchCertificate(txtHost.Text.Trim(), port, chkUseSsl.Checked);
                var msg = $"Pin this {(info.IsCa ? "CA (root) certificate" : "server certificate")}?\n\n" +
                          $"Subject: {info.Subject}\nIssuer: {info.Issuer}\nExpires: {info.NotAfter:yyyy-MM-dd}\n" +
                          $"SHA-256: {info.Thumbprint}\n\nVerify this thumbprint with your IT team before trusting it.";
                if (MessageBox.Show(msg, "Trust Certificate", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    txtThumbprint.Text = info.Thumbprint;
                    cmbCertMode.SelectedIndex = (int)CertTrustMode.Pinned;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not fetch certificate: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async void BtnTestConnection_Click(object? sender, EventArgs e)
        {
            btnTestConnection.Enabled = false;
            try
            {
                var mode = GetSelectedTransportMode();

                if (mode == EmailTransportMode.MicrosoftGraph)
                {
                    string tenantId = txtTenantId.Text.Trim();
                    string clientId = txtClientId.Text.Trim();
                    string clientSecret = txtClientSecret.Text;
                    string senderMailbox = !string.IsNullOrWhiteSpace(txtGraphSenderUser.Text)
                        ? txtGraphSenderUser.Text.Trim()
                        : txtFromAddress.Text.Trim();

                    if (string.IsNullOrWhiteSpace(tenantId) ||
                        string.IsNullOrWhiteSpace(clientId) ||
                        string.IsNullOrWhiteSpace(clientSecret))
                    {
                        MessageBox.Show("Please enter Tenant ID, Client ID, and Client Secret for Microsoft Graph API.",
                            "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    if (!DispatchPolicy.TryValidateSingleEmail(senderMailbox, out _, out string senderErr))
                    {
                        MessageBox.Show($"Please enter a valid From Address or Graph Sender Mailbox:\n\n{senderErr}",
                            "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    string token = await _oauthTokenProvider.AcquireTokenAsync(tenantId, clientId, clientSecret, OAuthScopes.Graph);
                    var claims = OAuthJwtInspector.InspectPayload(token);
                    bool hasMailSend = claims?.Roles.Any(r => string.Equals(r, "Mail.Send", StringComparison.OrdinalIgnoreCase)) == true;
                    string rolesList = claims != null && claims.Roles.Count > 0 ? string.Join(", ", claims.Roles) : "(none)";

                    if (hasMailSend)
                    {
                        MessageBox.Show(
                            $"Microsoft Graph OAuth 2.0 connection was SUCCESSFUL!\n\n" +
                            $"Tenant ID: {claims?.TenantId ?? tenantId}\n" +
                            $"Audience: {claims?.Audience ?? OAuthScopes.Graph}\n" +
                            $"Granted App Roles: {rolesList}\n" +
                            $"Sender Mailbox: {senderMailbox}\n\n" +
                            "No test email was sent. Ensure Exchange Online RBAC for Applications grants access to the sender mailbox.",
                            "Microsoft Graph Connection Test", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else
                    {
                        MessageBox.Show(
                            $"OAuth 2.0 token acquired from Microsoft Entra ID, but 'Mail.Send' application permission was NOT found in the token.\n\n" +
                            $"Granted App Roles: {rolesList}\n\n" +
                            "Ask your M365 administrator to add Microsoft Graph Application permission 'Mail.Send' and grant Admin Consent.",
                            "Microsoft Graph Permission Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }

                // SMTP modes (SmtpBasic or SmtpOAuth2)
                if (string.IsNullOrWhiteSpace(txtHost.Text))
                {
                    MessageBox.Show("Please enter an SMTP Host.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!int.TryParse(txtPort.Text, out int port) || port < 1 || port > 65535)
                {
                    MessageBox.Show("Please enter a valid SMTP Port (1 - 65535). No default port fallback is used.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var testConfig = new SmtpConfig
                {
                    TransportMode = mode,
                    Host = txtHost.Text.Trim(),
                    Port = port,
                    Username = txtUsername.Text.Trim(),
                    Password = txtPassword.Text,
                    UseSsl = mode == EmailTransportMode.SmtpOAuth2 ? true : chkUseSsl.Checked,
                    CertTrustMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex),
                    PinnedThumbprint = txtThumbprint.Text,
                    OAuthTenantId = txtTenantId.Text.Trim(),
                    OAuthClientId = txtClientId.Text.Trim(),
                    OAuthClientSecret = txtClientSecret.Text
                };

                if (mode == EmailTransportMode.SmtpOAuth2)
                {
                    if (string.IsNullOrWhiteSpace(testConfig.Username) ||
                        string.IsNullOrWhiteSpace(testConfig.OAuthTenantId) ||
                        string.IsNullOrWhiteSpace(testConfig.OAuthClientId) ||
                        string.IsNullOrWhiteSpace(testConfig.OAuthClientSecret))
                    {
                        MessageBox.Show("SMTP AUTH with OAuth 2.0 requires SMTP Username, Tenant ID, Client ID, and Client Secret.",
                            "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }

                using (var client = new MailKit.Net.Smtp.SmtpClient
                {
                    Timeout = 15_000,
                    SslProtocols = MailKitSmtpTransport.AllowedTlsProtocols,
                    ServerCertificateValidationCallback = SmtpCertValidator.Create(testConfig)
                })
                {
                    var socketOption = MailKitSmtpTransport.ResolveSecureSocketOptions(testConfig);
                    await client.ConnectAsync(testConfig.Host, testConfig.Port, socketOption);

                    string authStatus;
                    if (mode == EmailTransportMode.SmtpOAuth2)
                    {
                        string token = await _oauthTokenProvider.AcquireTokenAsync(
                            testConfig.OAuthTenantId,
                            testConfig.OAuthClientId,
                            testConfig.OAuthClientSecret,
                            OAuthScopes.Smtp);
                        await client.AuthenticateAsync(new MailKit.Security.SaslMechanismOAuth2(testConfig.Username, token));
                        authStatus = $"Authenticated via OAuth 2.0 (XOAUTH2) as: {testConfig.Username}";
                    }
                    else if (!string.IsNullOrEmpty(testConfig.Username) && !string.IsNullOrEmpty(testConfig.Password))
                    {
                        await client.AuthenticateAsync(testConfig.Username, testConfig.Password);
                        authStatus = $"Authenticated (Basic Auth) as: {testConfig.Username}";
                    }
                    else
                    {
                        authStatus = "Anonymous (Unauthenticated Relay)";
                    }

                    var caps = client.Capabilities;
                    await client.DisconnectAsync(true);

                    MessageBox.Show(
                        $"Connection to {testConfig.Host}:{testConfig.Port} ({socketOption}, TLS 1.2/1.3) was SUCCESSFUL!\n\n" +
                        $"Auth: {authStatus}\n" +
                        $"Server Capabilities: {caps}",
                        "SMTP Connection Test", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Connection failed: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnTestConnection.Enabled = true;
            }
        }

        private void BtnSaveProfiles_Click(object? sender, EventArgs e)
        {
            SyncFormToActiveProfile();

            var errors = DispatchPolicy.ValidateAllProfiles(_profilesBinding.ToList());
            if (errors.Count > 0)
            {
                MessageBox.Show(
                    "Cannot save profiles — please fix the following validation errors:\n\n• " + string.Join("\n• ", errors.Take(12)),
                    "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var profileList = _profilesBinding.ToList();
            _profileManager.SaveProfiles(profileList);
            try
            {
                DispatchPolicy.EnsureProfileArchiveFolders(txtOutputFolder.Text.Trim(), profileList);
            }
            catch (Exception dirEx)
            {
                HipodocLogger.Warn("Form1", $"Profiles saved, but could not pre-create archive folders: {dirEx.Message}");
            }
            _hasUnsavedChanges = false;
            _profilesBinding.ResetBindings();
            MessageBox.Show("Profiles validated and saved atomically to profiles.json.\nArchive folders for each profile are ready under Output\\Archive\\<ProfileId>.", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private DispatchMode GetSelectedDispatchMode()
        {
            return cmbDispatchMode.SelectedIndex switch
            {
                0 => DispatchMode.DryRun,
                1 => DispatchMode.TestRedirect,
                _ => DispatchMode.Live
            };
        }

        private void CmbDispatchMode_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (_isLoadingSettings) return;

            var selected = GetSelectedDispatchMode();
            if (selected == DispatchMode.Live && _lastDispatchMode != DispatchMode.Live)
            {
                var confirm = MessageBox.Show(
                    "Switch Dispatch Mode to LIVE (Production)?\n\nAll valid emails will be delivered to real customer email addresses.",
                    "Confirm LIVE Mode", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (confirm != DialogResult.Yes)
                {
                    _isLoadingSettings = true;
                    cmbDispatchMode.SelectedIndex = (int)_lastDispatchMode;
                    _isLoadingSettings = false;
                    return;
                }
            }

            _lastDispatchMode = selected;
            txtTestRedirectEmail.Enabled = (selected == DispatchMode.TestRedirect);
            SystemStateManager.SaveDispatchSettings(selected, txtTestRedirectEmail.Text.Trim());
            UpdateDispatchModeBanner(selected);
        }

        private void UpdateDispatchModeBanner(DispatchMode mode)
        {
            switch (mode)
            {
                case DispatchMode.DryRun:
                    lblDispatchBanner.Text = "DRY RUN MODE ACTIVE — All validation runs normally, ZERO emails will be sent via SMTP";
                    lblDispatchBanner.BackColor = Color.SteelBlue;
                    break;
                case DispatchMode.TestRedirect:
                    string target = string.IsNullOrWhiteSpace(txtTestRedirectEmail.Text)
                        ? "<SET TEST EMAIL>"
                        : txtTestRedirectEmail.Text.Trim();
                    lblDispatchBanner.Text = $"TEST REDIRECT MODE ACTIVE — All emails redirected to: {target} (CC/BCC stripped)";
                    lblDispatchBanner.BackColor = Color.DarkOrange;
                    break;
                default:
                    lblDispatchBanner.Text = "LIVE PRODUCTION MODE — Strict Site-Prefix & Zero-Fallback Validation Active";
                    lblDispatchBanner.BackColor = Color.ForestGreen;
                    break;
            }
        }

        private void LoadSettings()
        {
            _isLoadingSettings = true;
            try
            {
                var state = SystemStateManager.GetState();
                txtInputFolder.Text = state.InputFolder ?? "";
                txtOutputFolder.Text = state.OutputFolder ?? "";

                DispatchMode mode = DispatchMode.Live;
                try { mode = DispatchPolicy.ParseDispatchMode(state.DispatchMode); } catch { mode = DispatchMode.Live; }
                _lastDispatchMode = mode;

                cmbDispatchMode.SelectedIndex = (int)mode;
                txtTestRedirectEmail.Text = state.TestRedirectEmail ?? "";
                txtTestRedirectEmail.Enabled = (mode == DispatchMode.TestRedirect);
                UpdateDispatchModeBanner(mode);
            }
            finally
            {
                _isLoadingSettings = false;
            }

            txtInputFolder.TextChanged += (s, e) =>
            {
                if (!_isLoadingSettings) SystemStateManager.SaveFolders(txtInputFolder.Text.Trim(), txtOutputFolder.Text.Trim());
            };
            txtOutputFolder.TextChanged += (s, e) =>
            {
                if (!_isLoadingSettings) SystemStateManager.SaveFolders(txtInputFolder.Text.Trim(), txtOutputFolder.Text.Trim());
            };
        }

        private void UpdateEngineStatusUI(string status, bool isOffline, int workerPid)
        {
            if (this.InvokeRequired)
            {
                this.Invoke(new Action<string, bool, int>(UpdateEngineStatusUI), status, isOffline, workerPid);
                return;
            }

            string pidInfo = workerPid > 0 ? $" [PID: {workerPid}]" : "";
            string svcTag = WindowsServiceHelper.IsServiceInstalled() ? " [Windows Service]" : "";

            if (status == "STARTING")
            {
                btnStart.Enabled = false;
                btnStop.Enabled = false;
                lblServiceStatus.Text = $"⏳ STARTING ENGINE...{svcTag}";
                lblServiceStatus.ForeColor = Color.DodgerBlue;
            }
            else if (status == "STOPPING")
            {
                btnStart.Enabled = false;
                btnStop.Enabled = false;
                lblServiceStatus.Text = $"⏳ STOPPING ENGINE...{svcTag}";
                lblServiceStatus.ForeColor = Color.DodgerBlue;
            }
            else if (status == "LICENSE_INVALID")
            {
                btnStart.Enabled = false;
                btnStop.Enabled = false;
                lblServiceStatus.Text = $"✖ BLOCKED - LICENSE INVALID{svcTag}";
                lblServiceStatus.ForeColor = Color.Crimson;
            }
            else if (isOffline)
            {
                btnStart.Enabled = true;
                btnStop.Enabled = false;
                lblServiceStatus.Text = $"○ SERVICE OFFLINE (Click Start to Launch){svcTag}";
                lblServiceStatus.ForeColor = Color.Crimson;
            }
            else if (string.Equals(status, "RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                btnStart.Enabled = false;
                btnStop.Enabled = true;
                lblServiceStatus.Text = $"● ENGINE RUNNING (Active Monitoring){svcTag}{pidInfo}";
                lblServiceStatus.ForeColor = Color.ForestGreen;
            }
            else // STOPPED / STANDBY
            {
                btnStart.Enabled = true;
                btnStop.Enabled = false;
                lblServiceStatus.Text = $"■ ENGINE STOPPED (Standby){svcTag}{pidInfo}";
                lblServiceStatus.ForeColor = Color.DarkOrange;
            }
        }

        private void BtnStart_Click(object? sender, EventArgs e)
        {
            // Guard 1: Block starting if unsaved profile changes exist
            SyncFormToActiveProfile();
            if (_hasUnsavedChanges)
            {
                MessageBox.Show(
                    "You have unsaved changes in RPT Profiles.\n\nPlease click 'Save Profiles' before starting the engine so the background worker uses your latest configuration.",
                    "Unsaved Profile Changes", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tabControl.SelectedTab = tabControl.TabPages[1];
                return;
            }

            // Guard 2: Explicit non-empty Input/Output folders (no local fallback)
            string inputDir = txtInputFolder.Text.Trim();
            string outputDir = txtOutputFolder.Text.Trim();
            if (string.IsNullOrWhiteSpace(inputDir) || !Directory.Exists(inputDir))
            {
                MessageBox.Show($"Input Folder '{inputDir}' is empty or does not exist.\n\nPlease configure a valid existing Input Folder before starting.",
                    "Invalid Input Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                MessageBox.Show("Output/Archive Folder is required before starting the engine.",
                    "Invalid Output Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Guard 3: Validate Test Redirect email when TEST_REDIRECT mode is selected
            var dispatchMode = GetSelectedDispatchMode();
            string testRedirect = txtTestRedirectEmail.Text.Trim();
            if (dispatchMode == DispatchMode.TestRedirect &&
                !DispatchPolicy.TryValidateEmailList(testRedirect, out _, out string redirErr))
            {
                MessageBox.Show($"TEST REDIRECT mode requires a valid Test Redirect Email:\n\n{redirErr}",
                    "Invalid Test Redirect Email", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Guard 4: Strict profiles.json validation before starting worker
            try
            {
                _profileManager.LoadProfilesStrict();
            }
            catch (Exception profEx)
            {
                MessageBox.Show($"Cannot start engine — profile configuration is invalid:\n\n{profEx.Message}",
                    "Profile Validation Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                tabControl.SelectedTab = tabControl.TabPages[1];
                return;
            }

            SystemStateManager.SaveFolders(inputDir, outputDir);
            SystemStateManager.SaveDispatchSettings(dispatchMode, testRedirect);

            var licenseRes = LicenseValidator.TryValidate();
            if (!licenseRes.IsValid)
            {
                KillBackgroundWorkers();
                SystemStateManager.SetCommand("STOP");
                UpdateEngineStatusUI("LICENSE_INVALID", true, 0);
                MessageBox.Show(
                    $"{licenseRes.Message}\n\nPlease activate your license before starting document monitoring.",
                    "License Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tabControl.SelectedTab = tabControl.TabPages[3]; // Switch to Licensing tab
                return;
            }

            // Immediate optimistic feedback
            UpdateEngineStatusUI("STARTING", false, 0);

            // Set START command BEFORE spawning the worker so a freshly launched detached worker
            // never reads a stale STOP/KILL command on its first tick.
            SystemStateManager.SetCommand("START");

            var state = SystemStateManager.GetState();
            bool isOffline = !SystemStateManager.IsWorkerOnline(state);

            if (isOffline)
            {
                if (WindowsServiceHelper.IsServiceInstalled())
                {
                    if (!WindowsServiceHelper.TryStartService(TimeSpan.FromSeconds(15), out string svcErr))
                    {
                        LogMessage($"[Warning] Could not start HIPODocs Windows Service: {svcErr}");
                        MessageBox.Show(
                            $"The 'HIPODocs' Windows Service is currently stopped and could not be started automatically:\n\n{svcErr}\n\n" +
                            "Please start the 'HIPODocs' service from Windows Services (services.msc) as Administrator. " +
                            "Once running, it will start automatically on every server reboot.",
                            "Windows Service Start Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                else
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = "--service",
                            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                            UseShellExecute = true,
                            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                        };
                        System.Diagnostics.Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        LogMessage($"[Warning] Failed to start background worker: {ex.Message}");
                    }
                }
            }
        }

        private void BtnStop_Click(object? sender, EventArgs e)
        {
            UpdateEngineStatusUI("STOPPING", false, 0);
            SystemStateManager.SetCommand("STOP");
        }

        private int _licenseCheckCounter = 0;
        private int _lastLogStreamCount = 0;
        private string _lastLogStreamDate = "";

        private void StatusTimer_Tick(object? sender, EventArgs e)
        {
            // Periodically check license in GUI (every 6 seconds / 3 ticks)
            _licenseCheckCounter++;
            if (_licenseCheckCounter >= 3)
            {
                _licenseCheckCounter = 0;
                var lic = LicenseValidator.TryValidate();
                if (!lic.IsValid)
                {
                    KillBackgroundWorkers();
                    SystemStateManager.SetCommand("STOP");
                    UpdateEngineStatusUI("LICENSE_INVALID", true, 0);
                    UpdateLicenseStatus();
                    return;
                }
            }

            var state = SystemStateManager.GetState();
            bool isOffline = !SystemStateManager.IsWorkerOnline(state);

            UpdateEngineStatusUI(state.CurrentStatus, isOffline, state.WorkerPid);

            // Live stream background logs to Dashboard rtbLogs
            StreamLiveLogs();
        }

        private void StreamLiveLogs()
        {
            try
            {
                string dateStr = DateTime.Now.ToString("yyyy-MM-dd");
                if (!string.Equals(_lastLogStreamDate, dateStr, StringComparison.Ordinal))
                {
                    _lastLogStreamDate = dateStr;
                    _lastLogStreamCount = 0;
                }
                string logFile = Path.Combine(AppPaths.LogsDirectory, $"log_{dateStr}.json");
                if (!File.Exists(logFile)) return;

                string content;
                using (var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs))
                {
                    content = sr.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(content)) return;
                var logs = System.Text.Json.JsonSerializer.Deserialize<List<LogEntry>>(content);
                if (logs == null || logs.Count <= _lastLogStreamCount) return;

                var newEntries = logs.Skip(_lastLogStreamCount).ToList();
                _lastLogStreamCount = logs.Count;

                foreach (var entry in newEntries)
                {
                    Color entryColor = Color.FromArgb(40, 40, 40);
                    string levelTag = entry.Level;

                    if (entry.Level == "BOUNCE" || entry.Status == "BOUNCED")
                    {
                        entryColor = Color.DarkOrange;
                        levelTag = string.IsNullOrWhiteSpace(entry.ErrorCode) ? "BOUNCE" : $"BOUNCE ({entry.ErrorCode})";
                    }
                    else if (entry.Level == "ERROR" || entry.Status == "FAILED")
                    {
                        entryColor = Color.Crimson;
                        levelTag = string.IsNullOrWhiteSpace(entry.ErrorCode) ? "ERROR" : $"ERROR ({entry.ErrorCode})";
                    }
                    else if (entry.Status == "SUCCESS")
                    {
                        entryColor = Color.ForestGreen;
                        levelTag = "SUCCESS";
                    }
                    else if (entry.Level == "WARN")
                    {
                        entryColor = Color.DarkGoldenrod;
                    }

                    string stageTag = string.IsNullOrWhiteSpace(entry.Stage) ? "" : $"[{entry.Stage}] ";
                    string docTag = string.IsNullOrWhiteSpace(entry.DocumentNumber) ? "" : $"[{entry.DocumentNumber}] ";
                    string line = $"[{entry.Timestamp}] [{levelTag}] {stageTag}{docTag}{entry.Message}";

                    // Prepend at index 0 so the most recent log entry is always at the top
                    rtbLogs.SelectionStart = 0;
                    rtbLogs.SelectionLength = 0;
                    rtbLogs.SelectionColor = entryColor;
                    rtbLogs.SelectedText = line + Environment.NewLine;
                    rtbLogs.SelectionColor = rtbLogs.ForeColor;
                }
                rtbLogs.SelectionStart = 0;
                rtbLogs.ScrollToCaret();
            }
            catch
            {
                // Ignore transient file lock reading log stream
            }
        }

        private void SetInputsEnabled(bool enabled)
        {
            txtInputFolder.Enabled = enabled;
            txtOutputFolder.Enabled = enabled;
            lstProfiles.Enabled = enabled;
            btnAddProfile.Enabled = enabled;
            btnDeleteProfile.Enabled = enabled;
            btnTestConnection.Enabled = enabled;
            btnSaveProfiles.Enabled = enabled;
        }

        private void UpdateLicenseStatus()
        {
            var result = LicenseValidator.TryValidate();
            if (result.IsValid && result.Details != null)
            {
                lblLicenseStatus.Text = "✔ Software License is ACTIVE";
                lblLicenseStatus.ForeColor = Color.ForestGreen;
                
                lblLicenseDetails.Text = 
                    $"Plan: {result.Details.PlanCode}\n" +
                    $"Tenant ID: {result.Details.TenantId}\n" +
                    $"Expires: {result.Details.ExpiryDate:yyyy-MM-dd} ({result.Details.DaysRemaining} days remaining)\n" +
                    $"Max Companies: {result.Details.MaxCompanies} | Max Users: {result.Details.MaxUsers}";
                lblLicenseDetails.ForeColor = Color.FromArgb(50, 50, 50);
            }
            else
            {
                lblLicenseStatus.Text = result.State == LicenseState.Missing
                    ? "⚠ ACTIVATION REQUIRED"
                    : $"✖ LICENSE INVALID ({result.State})";
                lblLicenseStatus.ForeColor = Color.Crimson;

                lblLicenseDetails.Text = result.Message + "\n\nPlease click 'Upload License File' below to install your license.";
                lblLicenseDetails.ForeColor = Color.FromArgb(120, 20, 20);
            }
        }

        private void BtnUploadLicense_Click(object? sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog 
            { 
                Filter = "License Files (*.key;*.lic;*.txt)|*.key;*.lic;*.txt|All Files (*.*)|*.*", 
                Title = "Select License File" 
            })
            {
                if (ofd.ShowDialog() == DialogResult.OK)
                {
                    try
                    {
                        string token = File.ReadAllText(ofd.FileName).Trim();
                        var verification = LicenseValidator.ValidateTokenString(token);
                        if (!verification.IsValid)
                        {
                            MessageBox.Show($"The selected file is not a valid license:\n\n{verification.Message}", 
                                "License Activation Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        AppPaths.EnsureDataDirectoryExists();
                        string target = AppPaths.LicenseFilePath;
                        File.WriteAllText(target, token);
                        UpdateLicenseStatus();

                        MessageBox.Show(
                            $"License successfully activated!\n\n" +
                            $"Plan: {verification.Details?.PlanCode}\n" +
                            $"Expires: {verification.Details?.ExpiryDate:yyyy-MM-dd}\n" +
                            $"Days Remaining: {verification.Details?.DaysRemaining}",
                            "Activation Successful", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Failed to activate license: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        private void WireUpDirtyTracking()
        {
            txtProfileId.TextChanged += MarkDirty;
            cmbTransportMode.SelectedIndexChanged += MarkDirty;
            txtSubject.TextChanged += MarkDirty;
            txtFromName.TextChanged += MarkDirty;
            txtFromAddress.TextChanged += MarkDirty;
            txtHost.TextChanged += MarkDirty;
            txtPort.TextChanged += MarkDirty;
            txtUsername.TextChanged += MarkDirty;
            txtPassword.TextChanged += MarkDirty;
            chkUseSsl.CheckedChanged += MarkDirty;
            chkEnableEncryption.CheckedChanged += MarkDirty;
            cmbCertMode.SelectedIndexChanged += MarkDirty;
            txtThumbprint.TextChanged += MarkDirty;
            txtTenantId.TextChanged += MarkDirty;
            txtClientId.TextChanged += MarkDirty;
            txtClientSecret.TextChanged += MarkDirty;
            txtGraphSenderUser.TextChanged += MarkDirty;
            txtCC.TextChanged += MarkDirty;
            txtBCC.TextChanged += MarkDirty;
            txtStaticAttachment.TextChanged += MarkDirty;
            rtbHtmlTemplate.TextChanged += MarkDirty;
        }

        private void MarkDirty(object? sender, EventArgs e)
        {
            if (!_isPopulatingForm)
            {
                _hasUnsavedChanges = true;
            }
        }

        private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
        {
            SyncFormToActiveProfile();
            if (_hasUnsavedChanges)
            {
                var res = MessageBox.Show(
                    "You have unsaved changes in your profiles.\n\nWould you like to save them before exiting?",
                    "Unsaved Profile Changes",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);

                if (res == DialogResult.Yes)
                {
                    var errors = DispatchPolicy.ValidateAllProfiles(_profilesBinding.ToList());
                    if (errors.Count > 0)
                    {
                        MessageBox.Show(
                            "Cannot save profiles — please fix validation errors first:\n\n• " + string.Join("\n• ", errors.Take(10)),
                            "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        e.Cancel = true;
                        return;
                    }
                    var profileList = _profilesBinding.ToList();
                    _profileManager.SaveProfiles(profileList);
                    try
                    {
                        DispatchPolicy.EnsureProfileArchiveFolders(txtOutputFolder.Text.Trim(), profileList);
                    }
                    catch { }
                    _hasUnsavedChanges = false;
                }
                else if (res == DialogResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
            }

            // Keep the background worker running when the GUI closes.
            // The engine is only stopped when the user explicitly opens the app and clicks "Stop Engine".
        }

        private static void KillBackgroundWorkers()
        {
            if (WindowsServiceHelper.IsServiceInstalled())
            {
                // Keep the installed Windows Service alive in locked standby instead of force-killing SCM host
                try
                {
                    SystemStateManager.SetCommand("STOP");
                }
                catch { }
                return;
            }

            try
            {
                SystemStateManager.SetCommand("KILL");
            }
            catch { }

            try
            {
                int currentPid = Environment.ProcessId;
                string currentProcessName = Process.GetCurrentProcess().ProcessName;
                if (string.Equals(currentProcessName, "dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    return; // Do not kill CLI host when running via dotnet run
                }

                foreach (var proc in Process.GetProcessesByName("HIPODocs"))
                {
                    try
                    {
                        if (proc.Id != currentPid && !proc.HasExited)
                        {
                            if (proc.MainWindowHandle == IntPtr.Zero)
                            {
                                proc.Kill();
                                proc.WaitForExit(1000);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void LogMessage(string msg)
        {
            if (this.InvokeRequired)
            {
                this.Invoke(new Action<string>(LogMessage), msg);
                return;
            }
            rtbLogs.SelectionStart = 0;
            rtbLogs.SelectionLength = 0;
            rtbLogs.SelectedText = msg + Environment.NewLine;
            rtbLogs.SelectionStart = 0;
            rtbLogs.ScrollToCaret();
        }
    }
}
