using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EGNS
{
    public partial class Main : Form
    {
        private const int WM_SIZE = 0x0005;
        private const int SIZE_RESTORED = 0;
        private const int SIZE_MINIMIZED = 1;
        private const int SIZE_MAXIMIZED = 2;
        private const int DesignWidth = 1920;
        private const int DesignHeight = 1040;
        private const float MinimumInterfaceScale = 0.65F;
        private const float MaximumInterfaceScale = 1.50F;
        private Form form;
        private LoadingView loading;
        private Task<REV.Input> work;
        private volatile bool closing;
        private CancellationTokenSource load;
        private float scale = 1.0F;
        private bool layoutReady;
        private bool layoutBusy;
        private bool wasMinimized;
        private const string FeedbackEmail = "info@rinf.net";
        private const int EM_SETCHARFORMAT = 0x0444;
        private const int SCF_SELECTION = 0x0001;
        private const uint CFM_LINK = 0x00000020;
        private const uint CFE_LINK = 0x00000020;
        private RichTextBox feedback;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct CHARFORMAT2
        {
            public int cbSize;
            public uint dwMask;
            public uint dwEffects;
            public int yHeight;
            public int yOffset;
            public int crTextColor;
            public byte bCharSet;
            public byte bPitchAndFamily;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szFaceName;
            public short wWeight;
            public short sSpacing;
            public int crBackColor;
            public int lcid;
            public uint dwReserved;
            public short sStyle;
            public short wKerning;
            public byte bUnderlineType;
            public byte bAnimation;
            public byte bRevAuthor;
            public byte bReserved1;
        }

        public Main()
        {
            Opacity = 0;
            InitializeComponent();
            SetupWindow();
            SetupHome();
            SetupFeedback();
        }

        protected override void OnLoad(EventArgs e)
        {
            Rectangle workingArea = Screen.FromHandle(Handle).WorkingArea;
            if (Bounds != workingArea)
            {
                Bounds = workingArea;
            }

            LayoutView();
            base.OnLoad(e);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutView();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != WM_SIZE || !layoutReady)
                return;

            int sizeState = m.WParam.ToInt32();
            if (sizeState == SIZE_MINIMIZED)
            {
                wasMinimized = true;
            }
            else if (wasMinimized && (sizeState == SIZE_RESTORED || sizeState == SIZE_MAXIMIZED))
            {
                wasMinimized = false;
                Post(RedrawRestoredWindow);
            }
        }

        private void RedrawRestoredWindow()
        {
            if (closing || IsDisposed || Disposing || WindowState == FormWindowState.Minimized)
                return;

            LayoutView();
            Invalidate(true);
        }

        private void Main_Shown(object sender, EventArgs e)
        {
            try
            {
                Refresh();
            }
            finally
            {
                Opacity = 1;
            }

            Screen screen = Screen.FromControl(this);
            Rectangle bounds = screen.Bounds;
            if (bounds.Width < 1920 || bounds.Height < 1080)
            {
                MessageBox.Show("For the best user experience, a minimum display resolution of 1920 × 1080 (Full HD) is strongly recommended.\n\n" + $"Current display resolution: {bounds.Width} × {bounds.Height}", "Display Resolution Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.Cancel || closing)
                return;
            closing = true;
            CancellationTokenSource cancel = load;
            Task<REV.Input> task = work;
            cancel?.Cancel();
            load = null;
            work = null;
            loading?.Dispose();
            loading = null;
            ClearView();
            if (task == null)
            {
                cancel?.Dispose();
                return;
            }

            task.ContinueWith(done =>
            {
                if (done.Status == TaskStatus.RanToCompletion)
                    done.Result.Dispose();
                else
                    _ = done.Exception;
                cancel?.Dispose();
            }, TaskScheduler.Default);
        }

        private void SetupWindow()
        {
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            pnlForm.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            btnMinimize.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Rectangle workingArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            float detectedScale = Math.Min(workingArea.Width / (float)DesignWidth, workingArea.Height / (float)DesignHeight);
            scale = Clamp(detectedScale, MinimumInterfaceScale, MaximumInterfaceScale);
            SuspendLayout();
            if (Math.Abs(scale - 1.0F) > 0.001F)
            {
                Scale(new SizeF(scale, scale));
            }

            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Normal;
            Bounds = workingArea;
            layoutReady = true;
            LayoutView();
            ResumeLayout(true);
        }

        private void btnClose_Click(object sender, EventArgs e)
        {
            Close();
        }

        private void btnMinimize_Click(object sender, EventArgs e)
        {
            WindowState = FormWindowState.Minimized;
        }

        private bool ConfirmClose()
        {
            if (form == null || form.IsDisposed)
            {
                return true;
            }

            string moduleName = form is DAQ ? "DAQ" : form is REV ? "REV" : "Module";
            DialogResult result = MessageBox.Show(this, "The current module will be closed.\n\nAre you sure?", "Close " + moduleName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            return result == DialogResult.Yes;
        }

        private void LayoutView()
        {
            if (!layoutReady || layoutBusy || WindowState == FormWindowState.Minimized)
            {
                return;
            }

            layoutBusy = true;
            try
            {
                int menuHeight = ScaleValue(64);
                int outerMargin = ScaleValue(12);
                int contentGap = ScaleValue(8);
                pnlMenu.SetBounds(0, 0, ClientSize.Width, menuHeight);
                AlignWindowButtons();
                int contentTop = pnlMenu.Bottom + contentGap;
                int contentWidth = Math.Max(0, ClientSize.Width - (outerMargin * 2));
                int contentHeight = Math.Max(0, ClientSize.Height - contentTop - outerMargin);
                pnlBorder.SetBounds(outerMargin, contentTop, contentWidth, contentHeight);
                CenterImportPanel();
            }
            finally
            {
                layoutBusy = false;
            }
        }

        private void AlignWindowButtons()
        {
            int menuHeight = pnlMenu.ClientSize.Height;
            int rightEdge = pnlMenu.ClientSize.Width;
            btnClose.SetBounds(rightEdge - btnClose.Width, 0, btnClose.Width, menuHeight);
            rightEdge = btnClose.Left;
            btnMinimize.SetBounds(rightEdge - btnMinimize.Width, 0, btnMinimize.Width, menuHeight);
        }

        private void CenterImportPanel()
        {
            int left = Math.Max(0, (pnlForm.ClientSize.Width - pnlImport.Width) / 2);
            int top = Math.Max(0, (pnlForm.ClientSize.Height - pnlImport.Height) / 2);
            pnlImport.Location = new Point(left, top);
        }

        private int ScaleValue(int designValue)
        {
            return Math.Max(1, (int)Math.Round(designValue * scale));
        }

        private static float Clamp(float value, float minimum, float maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        private static void FitForm(Form frm, Size availableSize)
        {
            Size designSize = frm.ClientSize;
            if (designSize.Width <= 0 || designSize.Height <= 0 || availableSize.Width <= 0 || availableSize.Height <= 0)
            {
                return;
            }

            float scale = Math.Min(availableSize.Width / (float)designSize.Width, availableSize.Height / (float)designSize.Height);
            if (scale >= 0.999F)
            {
                return;
            }

            frm.AutoScaleMode = AutoScaleMode.None;
            frm.Scale(new SizeF(scale, scale));
        }

        private void SetupHome()
        {
            foreach (Control control in new Control[]
            {
                picLogo,
                lblTitle,
                lblDevice
            })
            {
                if (control == null)
                {
                    continue;
                }

                control.Cursor = Cursors.Hand;
                control.Click -= HomeNavigation_Click;
                control.Click += HomeNavigation_Click;
            }
        }

        private void HomeNavigation_Click(object sender, EventArgs e)
        {
            ReturnToHome();
        }

        private void btnDAQ_Click(object sender, EventArgs e)
        {
            if (form != null && !form.IsDisposed)
            {
                if (!ConfirmClose())
                {
                    return;
                }
            }

            pnlImport.Visible = false;
            OpenView(() => new DAQ(), "DAQ");
        }

        private void btnREV_Click(object sender, EventArgs e)
        {
            if (form != null && !form.IsDisposed)
            {
                if (!ConfirmClose())
                {
                    return;
                }

                pnlImport.Visible = false;
                ClearView();
            }

            CenterImportPanel();
            pnlImport.Enabled = true;
            pnlImport.Visible = true;
            pnlImport.BringToFront();
        }

        private void ReturnToHome()
        {
            if (load != null)
            {
                return;
            }

            if (!ConfirmClose())
            {
                return;
            }

            pnlImport.Visible = false;
            ClearView();
        }

        private void ClearView()
        {
            Form old = form;
            form = null;
            if (old != null)
            {
                old.FormClosed -= ViewClosed;
                old.Close();
                pnlHost.Controls.Remove(old);
                old.Dispose();
            }

            UpdateView();
        }

        private void UpdateView()
        {
            if (closing || IsDisposed || Disposing)
                return;
            bool busy = load != null;
            btnDAQ.Enabled = !busy;
            btnREV.Enabled = !busy;
            pnlHome.Visible = !busy && form == null;
            pnlHost.Visible = !busy && form != null;
        }

        private void ViewClosed(object sender, FormClosedEventArgs e)
        {
            if (!ReferenceEquals(form, sender))
                return;
            pnlHost.Controls.Remove(form);
            form = null;
            UpdateView();
        }

        private void OpenView(Func<Form> create, string module)
        {
            if (closing || load != null)
                return;
            CancellationTokenSource cancel = new CancellationTokenSource();
            load = cancel;
            UpdateView();
            loading = new LoadingView(module);
            pnlForm.Controls.Add(loading);
            loading.BringToFront();
            loading.Refresh();
            if (!Post(() => Prepare(create, cancel)))
            {
                load = null;
                loading.Dispose();
                loading = null;
                cancel.Dispose();
                UpdateView();
            }
        }

        private void Prepare(Func<Form> create, CancellationTokenSource cancel)
        {
            if (closing || !ReferenceEquals(load, cancel))
                return;
            try
            {
                ClearView();
                Form next = create();
                form = next;
                next.FormClosed += ViewClosed;
                next.TopLevel = false;
                next.FormBorderStyle = FormBorderStyle.None;
                next.WindowState = FormWindowState.Normal;
                pnlHost.Bounds = pnlForm.ClientRectangle;
                FitForm(next, pnlForm.ClientSize);
                next.Dock = DockStyle.Fill;
                pnlHost.Controls.Add(next);
                next.Bounds = pnlHost.ClientRectangle;
                _ = next.Handle;
                if (!(next is REV rev))
                {
                    Complete(cancel, null);
                    return;
                }

                string samples = rev.Samples;
                string video = rev.Video;
                CancellationToken token = cancel.Token;
                Task<REV.Input> task = Task.Run(() => REV.Read(samples, video, text =>
                {
                    Post(() =>
                    {
                        if (ReferenceEquals(load, cancel) && loading != null)
                            loading.Text = text;
                    });
                }, token), token);
                work = task;
                task.ContinueWith(done =>
                {
                    if (Post(() => Complete(cancel, done)))
                        return;
                    if (done.Status == TaskStatus.RanToCompletion)
                        done.Result.Dispose();
                    else
                        _ = done.Exception;
                    if (!closing)
                        cancel.Dispose();
                }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                Complete(cancel, null, ex);
            }
        }

        private void Complete(CancellationTokenSource cancel, Task<REV.Input> task, Exception error = null)
        {
            using (REV.Input data = task?.Status == TaskStatus.RanToCompletion ? task.Result : null)
            {
                if (closing || !ReferenceEquals(load, cancel))
                    return;
                Exception videoError = data?.VideoError;
                try
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    if (task?.IsCanceled == true)
                        throw new OperationCanceledException();
                    if (task?.IsFaulted == true)
                        error = task.Exception.GetBaseException();
                    if (error != null)
                        throw error;
                    if (form is REV rev)
                        rev.Init(data);
                    form.Show();
                    form.PerformLayout();
                }
                catch (OperationCanceledException)
                {
                    ClearView();
                }
                catch (Exception ex)
                {
                    ClearView();
                    error = ex;
                }
                finally
                {
                    load = null;
                    work = null;
                    loading?.Dispose();
                    loading = null;
                    cancel.Dispose();
                    UpdateView();
                }

                if (error != null)
                    MessageBox.Show(this, "Failed to load the module.\n\n" + error.Message, "Loading error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else if (videoError != null)
                    MessageBox.Show(this, "The recording is ready, but the video could not be opened.\n\n" + videoError.Message, "Video error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private bool Post(Action action)
        {
            if (closing || IsDisposed || Disposing || !IsHandleCreated)
                return false;
            try
            {
                BeginInvoke(action);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void btnSelectSamples_Click(object sender, EventArgs e)
        {
            string selectedFile = SelectFile("Select an EGNS file", "EGNS files (*.egns)|*.egns", "egns");
            if (!string.IsNullOrEmpty(selectedFile))
            {
                txtSamples.Text = selectedFile;
            }
        }

        private void btnSelectVideo_Click(object sender, EventArgs e)
        {
            string selectedFile = SelectFile("Select AVI file", "AVI files (*.avi)|*.avi", "avi");
            if (!string.IsNullOrEmpty(selectedFile))
            {
                txtVideo.Text = selectedFile;
            }
        }

        private void btnImportClose_Click(object sender, EventArgs e)
        {
            pnlImport.Visible = false;
        }

        private void btnImport_Click(object sender, EventArgs e)
        {
            string rawSamplesPath = txtSamples.Text.Trim();
            string videoPath = txtVideo.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawSamplesPath))
            {
                MessageBox.Show("Please select an EGNS samples file.", "Missing file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!File.Exists(rawSamplesPath))
            {
                MessageBox.Show("The selected EGNS samples file does not exist.", "File not found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!HasExtension(rawSamplesPath, ".egns"))
            {
                MessageBox.Show("The samples must be an EGNS file.", "Invalid file type", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (cmbVideo.Checked)
            {
                if (string.IsNullOrWhiteSpace(videoPath))
                {
                    MessageBox.Show("Please select a video file.", "Missing file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                if (!File.Exists(videoPath))
                {
                    MessageBox.Show("The selected video file does not exist.", "File not found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                if (!HasExtension(videoPath, ".avi"))
                {
                    MessageBox.Show("The video must be an AVI file.", "Invalid file type", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            else
            {
                videoPath = string.Empty;
            }

            pnlImport.Visible = false;
            OpenView(() => new REV(rawSamplesPath, videoPath), "REV");
        }

        private void cmbVideo_CheckedChanged(object sender, EventArgs e)
        {
            bool videoEnabled = cmbVideo.Checked;
            txtVideo.Enabled = videoEnabled;
            btnSelectVideo.Enabled = videoEnabled;
            btnSelectVideo.Visible = videoEnabled;
            if (!videoEnabled)
            {
                txtVideo.Clear();
            }
        }

        private static string SelectFile(string title, string filter, string defaultExtension)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = title;
                dialog.Filter = filter;
                dialog.FilterIndex = 1;
                dialog.Multiselect = false;
                dialog.DefaultExt = defaultExtension;
                dialog.AddExtension = true;
                dialog.CheckFileExists = true;
                dialog.CheckPathExists = true;
                return dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null;
            }
        }

        private static bool HasExtension(string filePath, string expectedExtension)
        {
            return string.Equals(Path.GetExtension(filePath), expectedExtension, StringComparison.OrdinalIgnoreCase);
        }

        private void SetupFeedback()
        {
            if (txtFeedback == null || txtFeedback.IsDisposed || txtFeedback.Parent == null)
            {
                return;
            }

            string feedbackText = (txtFeedback.Text ?? string.Empty).TrimEnd();
            int emailStart = feedbackText.IndexOf(FeedbackEmail, StringComparison.OrdinalIgnoreCase);
            if (emailStart < 0)
            {
                if (feedbackText.Length > 0)
                {
                    feedbackText += " " + FeedbackEmail;
                }
                else
                {
                    feedbackText = FeedbackEmail;
                }

                emailStart = feedbackText.IndexOf(FeedbackEmail, StringComparison.OrdinalIgnoreCase);
            }

            Control parent = txtFeedback.Parent;
            int originalIndex = parent.Controls.GetChildIndex(txtFeedback);
            feedback = new RichTextBox
            {
                Name = "feedback",
                Text = feedbackText,
                Font = txtFeedback.Font,
                ForeColor = txtFeedback.ForeColor,
                BackColor = Color.White,
                BorderStyle = BorderStyle.None,
                ReadOnly = true,
                DetectUrls = false,
                WordWrap = true,
                ScrollBars = RichTextBoxScrollBars.None,
                TabStop = false,
                Cursor = Cursors.Default,
                Location = txtFeedback.Location,
                Size = txtFeedback.Size,
                Anchor = txtFeedback.Anchor,
                Dock = txtFeedback.Dock
            };
            parent.Controls.Add(feedback);
            parent.Controls.SetChildIndex(feedback, originalIndex);
            txtFeedback.Visible = false;
            feedback.Select(emailStart, FeedbackEmail.Length);
            SetSelectionLink(feedback, true);
            feedback.Select(0, 0);
            feedback.LinkClicked += FeedbackLinkBox_LinkClicked;
            feedback.BringToFront();
        }

        private static void SetSelectionLink(RichTextBox richTextBox, bool link)
        {
            CHARFORMAT2 format = new CHARFORMAT2
            {
                cbSize = Marshal.SizeOf(typeof(CHARFORMAT2)),
                dwMask = CFM_LINK,
                dwEffects = link ? CFE_LINK : 0
            };
            SendMessage(richTextBox.Handle, EM_SETCHARFORMAT, new IntPtr(SCF_SELECTION), ref format);
        }

        private void FeedbackLinkBox_LinkClicked(object sender, LinkClickedEventArgs e)
        {
            if (!string.Equals(e.LinkText, FeedbackEmail, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = "mailto:" + FeedbackEmail, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Unable to open the default email application.\n\n" + "Please contact: " + FeedbackEmail + "\n\n" + "Technical details: " + ex.Message, "Email Client Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref CHARFORMAT2 lParam);
    }
}
