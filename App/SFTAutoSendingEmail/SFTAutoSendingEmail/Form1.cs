using System;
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
        private ProfileManager _profileManager;
        private BindingList<RptProfile> _profilesBinding;

        private MaterialTextBox txtInputFolder;
        private MaterialTextBox txtOutputFolder;
        private MaterialButton btnStart;
        private MaterialButton btnStop;
        private RichTextBox rtbLogs;
        
        private ListBox lstProfiles;
        private MaterialButton btnAddProfile;
        private MaterialButton btnDeleteProfile;
        
        private MaterialTextBox txtProfileId;
        private MaterialTextBox txtCC;
        private MaterialTextBox txtBCC;
        private MaterialTextBox txtHost;
        private MaterialTextBox txtPort;
        private MaterialTextBox txtUsername;
        private MaterialTextBox txtPassword;
        private MaterialSwitch chkUseSsl;
        private MaterialComboBox cmbCertMode;
        private MaterialTextBox txtThumbprint;
        private MaterialButton btnFetchCert;
        private MaterialCheckbox chkEnableEncryption;
        private MaterialTextBox txtSubject;
        private SplitContainer splitProfiles;
        private Panel pnlProfileDetails;
        private TableLayoutPanel detailsGrid;
        private int _templateRowIndex;
        private MaterialTextBox txtFromName;
        private MaterialTextBox txtFromAddress;
        private TextBox rtbHtmlTemplate;
        
        private MaterialButton btnTestConnection;
        private MaterialButton btnSaveProfiles;
        private WebBrowser webPreview;
        private MaterialTextBox txtStaticAttachment;
        private MaterialButton btnBrowseStaticAttachment;
        
        // Log Dashboard Controls
        private MaterialComboBox cmbLogDates;
        private DataGridView dgvLogs;
        private MaterialTextBox txtFilterEmail;
        private MaterialTextBox txtFilterLevel;
        private MaterialButton btnLoadLogs;

        private Label lblLicenseStatus;
        private Label lblLicenseDetails;
        private MaterialButton btnUploadLicense;

        private MaterialTabControl tabControl;
        private Label lblServiceStatus;
        private System.Windows.Forms.Timer _statusTimer;

        public Form1()
        {
            _profileManager = new ProfileManager();
            var loaded = _profileManager.LoadProfiles();
            if (!loaded.Any())
            {
                loaded.Add(new RptProfile
                {
                    Id = "INV",
                    SubjectTemplate = "Invoice {DocumentNumber} - {CompanyName}",
                    HtmlTemplate = "<h1>Invoice {DocumentNumber}</h1><p>Dear {CompanyName},</p><p>Please find attached your invoice {DocumentNumber}.</p>",
                    SmtpConfig = new SmtpConfig { Host = "smtp.example.com", Port = 587, FromName = "Hipo_Exchange" }
                });
                _profileManager.SaveProfiles(loaded);
            }
            _profilesBinding = new BindingList<RptProfile>(loaded);

            InitializeComponent();
            this.Text = "HIPO Docs";
            LoadSettings();

            var materialSkinManager = MaterialSkinManager.Instance;
            materialSkinManager.AddFormToManage(this);
            materialSkinManager.ColorScheme = new ColorScheme(Primary.BlueGrey800, Primary.BlueGrey900, Primary.BlueGrey500, Accent.LightBlue400, TextShade.WHITE);
            
            if (AppResources.AppIcon != null)
            {
                this.Icon = AppResources.AppIcon;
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

            txtInputFolder = Stretch(new MaterialTextBox { Hint = "Input folder path" });
            txtOutputFolder = Stretch(new MaterialTextBox { Hint = "Output / archive folder path" });

            int r = AddRow(dash);
            Place(dash, NewLabel("Input Folder (X3 Output):"), 0, r);
            Place(dash, txtInputFolder, 1, r);
            r = AddRow(dash);
            Place(dash, NewLabel("Output/Archive Folder:"), 0, r);
            Place(dash, txtOutputFolder, 1, r);

            btnStart = new MaterialButton { Text = "Start Engine", AutoSize = true };
            btnStart.Click += BtnStart_Click;
            btnStop = new MaterialButton { Text = "Stop Engine", AutoSize = true };
            btnStop.Click += BtnStop_Click;
            lblServiceStatus = new Label
            {
                Text = "SERVICE STATUS UNKNOWN",
                AutoSize = true,
                Font = new Font("Segoe UI", 12, FontStyle.Bold),
                Margin = new Padding(15, 14, 3, 3)
            };
            var dashButtons = NewFlow();
            dashButtons.Controls.AddRange(new Control[] { btnStart, btnStop, lblServiceStatus });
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
            Place(profRoot, NewLabel("Manage your dynamic RPT email profiles here. The 'Id' field matches the TYPE: tag in the PDF."), 0, r);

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
            btnDeleteProfile = Stretch(new MaterialButton { Text = "Delete Profile", AutoSize = false, Height = 36 });
            btnDeleteProfile.Click += BtnDeleteProfile_Click;

            var listButtons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = new Padding(4) };
            listButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddRow(listButtons); AddRow(listButtons);
            listButtons.Controls.Add(btnAddProfile, 0, 0);
            listButtons.Controls.Add(btnDeleteProfile, 0, 1);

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
            txtSubject = Stretch(new MaterialTextBox { Hint = "Email Subject  (e.g. {ProfileId} - {Date})" });
            txtFromName = Stretch(new MaterialTextBox { Hint = "From Name" });
            txtFromAddress = Stretch(new MaterialTextBox { Hint = "From Address" });
            txtHost = Stretch(new MaterialTextBox { Hint = "SMTP Host" });
            txtPort = Stretch(new MaterialTextBox { Hint = "SMTP Port" });
            txtUsername = Stretch(new MaterialTextBox { Hint = "SMTP Username" });
            txtPassword = Stretch(new MaterialTextBox { Hint = "SMTP Password", Password = true });
            chkUseSsl = new MaterialSwitch { Text = "Use SSL", AutoSize = true, Anchor = AnchorStyles.Left };
            chkEnableEncryption = new MaterialCheckbox { Text = "Enable PDF Encryption", AutoSize = true, Anchor = AnchorStyles.Left };

            cmbCertMode = Stretch(new MaterialComboBox { Hint = "Certificate Trust" });
            cmbCertMode.Items.AddRange(new object[] { "System (Windows store)", "Pinned thumbprint", "Allow untrusted (insecure)" });
            cmbCertMode.SelectedIndex = 0;
            btnFetchCert = new MaterialButton { Text = "Fetch & Trust", AutoSize = true, Anchor = AnchorStyles.Left };
            btnFetchCert.Click += BtnFetchCert_Click;
            txtThumbprint = Stretch(new MaterialTextBox { Hint = "Pinned SHA-256 thumbprint" });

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

            btnTestConnection = new MaterialButton { Text = "Test SMTP Connection", AutoSize = true };
            btnTestConnection.Click += BtnTestConnection_Click;
            btnSaveProfiles = new MaterialButton { Text = "Save Profiles", AutoSize = true };
            btnSaveProfiles.Click += BtnSaveProfiles_Click;
            var profButtons = NewFlow();
            profButtons.Controls.AddRange(new Control[] { btnTestConnection, btnSaveProfiles });
            r = AddRow(profRoot);
            Place(profRoot, profButtons, 0, r);

            tabProfiles.Controls.Add(profRoot);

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
            string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
            if (Directory.Exists(logDir))
            {
                var files = Directory.GetFiles(logDir, "log_*.json").Select(Path.GetFileNameWithoutExtension)
                                     .Select(f => f.Replace("log_", "")).OrderByDescending(d => d);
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

        private void BtnLoadLogs_Click(object sender, EventArgs e)
        {
            if (cmbLogDates.SelectedItem == null) return;
            string dateStr = cmbLogDates.SelectedItem.ToString();
            string logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs", $"log_{dateStr}.json");
            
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

        private void FilterLogs(object sender, EventArgs e)
        {
            var filtered = _currentLogs.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(txtFilterEmail.Text))
            {
                filtered = filtered.Where(l => l.Message.Contains(txtFilterEmail.Text, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(txtFilterLevel.Text))
            {
                filtered = filtered.Where(l => l.Level.Contains(txtFilterLevel.Text, StringComparison.OrdinalIgnoreCase));
            }
            DisplayLogs(filtered.ToList());
        }

        private void DisplayLogs(List<LogEntry> logs)
        {
            dgvLogs.DataSource = null;
            dgvLogs.DataSource = logs;
        }

        private void LstProfiles_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (lstProfiles.SelectedItem is RptProfile p)
            {
                txtProfileId.Text = p.Id;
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
                chkEnableEncryption.Checked = p.EnableEncryption;
                txtFromName.Text = p.SmtpConfig.FromName;
                txtFromAddress.Text = p.SmtpConfig.FromAddress;
                txtStaticAttachment.Text = p.StaticAttachmentPath;
                rtbHtmlTemplate.Text = p.HtmlTemplate;
            }
        }

        private void BtnAddProfile_Click(object sender, EventArgs e)
        {
            var newProfile = new RptProfile
            {
                Id = "NEW",
                SubjectTemplate = "Document {DocumentNumber} - {CompanyName}",
                HtmlTemplate = "<h1>Document {DocumentNumber}</h1><p>Dear {CompanyName},</p><p>Please find attached your document.</p>",
                SmtpConfig = new SmtpConfig { FromName = "Hipo_Exchange" }
            };
            _profilesBinding.Add(newProfile);
            lstProfiles.SelectedItem = newProfile;
        }

        private void BtnDeleteProfile_Click(object sender, EventArgs e)
        {
            if (lstProfiles.SelectedItem is RptProfile p)
            {
                var confirmResult = MessageBox.Show($"Are you sure you want to delete profile {p.Id}?", "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (confirmResult == DialogResult.Yes)
                {
                    _profilesBinding.Remove(p);
                    _profileManager.SaveProfiles(_profilesBinding.ToList());
                    MessageBox.Show("Profile deleted and changes saved.", "Deleted", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }

        private SmtpConfig BuildTrustConfigFromForm()
        {
            return new SmtpConfig
            {
                CertTrustMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex),
                PinnedThumbprint = txtThumbprint.Text
            };
        }

        private void BtnFetchCert_Click(object sender, EventArgs e)
        {
            try
            {
                int.TryParse(txtPort.Text, out int port);
                var info = SmtpCertValidator.FetchCertificate(txtHost.Text, port, chkUseSsl.Checked);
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

        private void BtnTestConnection_Click(object sender, EventArgs e)
        {
            try
            {
                using (var client = new MailKit.Net.Smtp.SmtpClient())
                {
                    int.TryParse(txtPort.Text, out int port);
                    client.ServerCertificateValidationCallback = SmtpCertValidator.Create(BuildTrustConfigFromForm());
                    client.Connect(txtHost.Text, port == 0 ? 587 : port, chkUseSsl.Checked ? MailKit.Security.SecureSocketOptions.StartTls : MailKit.Security.SecureSocketOptions.Auto);
                    if (!string.IsNullOrEmpty(txtUsername.Text) && !string.IsNullOrEmpty(txtPassword.Text))
                    {
                        client.Authenticate(txtUsername.Text, txtPassword.Text);
                    }
                    client.Disconnect(true);
                }
                MessageBox.Show("Connection successful!", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Connection failed: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BtnSaveProfiles_Click(object sender, EventArgs e)
        {
            if (lstProfiles.SelectedItem is RptProfile p)
            {
                p.Id = txtProfileId.Text;
                p.SubjectTemplate = txtSubject.Text;
                p.CC = txtCC.Text;
                p.BCC = txtBCC.Text;
                p.SmtpConfig.Host = txtHost.Text;
                if (int.TryParse(txtPort.Text, out int port)) p.SmtpConfig.Port = port;
                p.SmtpConfig.Username = txtUsername.Text;
                p.SmtpConfig.Password = txtPassword.Text;
                p.SmtpConfig.UseSsl = chkUseSsl.Checked;
                p.SmtpConfig.CertTrustMode = (CertTrustMode)Math.Max(0, cmbCertMode.SelectedIndex);
                p.SmtpConfig.PinnedThumbprint = txtThumbprint.Text;
                p.EnableEncryption = chkEnableEncryption.Checked;
                p.SmtpConfig.FromName = txtFromName.Text;
                p.SmtpConfig.FromAddress = txtFromAddress.Text;
                p.StaticAttachmentPath = txtStaticAttachment.Text;
                p.HtmlTemplate = rtbHtmlTemplate.Text;
                
                // Refresh listbox display
                _profilesBinding.ResetBindings();
            }

            _profileManager.SaveProfiles(_profilesBinding.ToList());
            MessageBox.Show("Profiles successfully saved to JSON database.", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void LoadSettings()
        {
            txtInputFolder.Text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Input");
            txtOutputFolder.Text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Output");
        }

        private void BtnStart_Click(object sender, EventArgs e)
        {
            var licenseRes = LicenseValidator.TryValidate();
            if (!licenseRes.IsValid)
            {
                MessageBox.Show(
                    $"{licenseRes.Message}\n\nPlease activate your license before starting document monitoring.",
                    "License Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tabControl.SelectedTab = tabControl.TabPages[3]; // Switch to Licensing tab
                return;
            }

            // Check if service is offline. If so, spawn it in the background!
            var state = SystemStateManager.GetState();
            bool isOffline = true;
            if (DateTime.TryParse(state.LastHeartbeat, out DateTime hb))
            {
                if ((DateTime.Now - hb).TotalSeconds <= 15)
                {
                    isOffline = false;
                }
            }

            if (isOffline)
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

            SystemStateManager.SetCommand("START");
        }

        private void BtnStop_Click(object sender, EventArgs e)
        {
            SystemStateManager.SetCommand("STOP");
        }

        private void StatusTimer_Tick(object sender, EventArgs e)
        {
            var state = SystemStateManager.GetState();
            bool isOffline = true;
            if (DateTime.TryParse(state.LastHeartbeat, out DateTime hb))
            {
                if ((DateTime.Now - hb).TotalSeconds <= 15)
                {
                    isOffline = false;
                }
            }

            if (isOffline)
            {
                lblServiceStatus.Text = "SERVICE OFFLINE";
                lblServiceStatus.ForeColor = Color.Red;
            }
            else
            {
                lblServiceStatus.Text = $"SERVICE ONLINE - {state.CurrentStatus}";
                lblServiceStatus.ForeColor = Color.Green;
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

        private void BtnUploadLicense_Click(object sender, EventArgs e)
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

                        string target = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "license.key");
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

        private void LogMessage(string msg)
        {
            if (this.InvokeRequired)
            {
                this.Invoke(new Action<string>(LogMessage), msg);
                return;
            }
            rtbLogs.AppendText(msg + Environment.NewLine);
            rtbLogs.ScrollToCaret();
        }
    }
}
