using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DiskCloner
{
    class MainForm : Form
    {
        ComboBox cbSrc, cbDst;
        ListView lvSrc, lvDst;
        CheckBox chkExpand, chkBoot;
        Button btnRefresh, btnStart, btnCancel;
        ProgressBar bar;
        Label lblPlan, lblProg, lblCur;
        TextBox txtLog;
        System.Windows.Forms.Timer timer;

        List<DiskInfo> disks = new List<DiskInfo>();
        List<DiskInfo> srcList = new List<DiskInfo>(), dstList = new List<DiskInfo>();
        ClonePlan plan;
        Progress prog;
        Thread worker;
        StreamWriter logFile;
        DateTime started;
        readonly Queue<KeyValuePair<DateTime, long>> samples = new Queue<KeyValuePair<DateTime, long>>();
        bool loading;

        public MainForm()
        {
            Text = "Disk Cloner";
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(920, 760);
            MinimumSize = new Size(800, 680);
            StartPosition = FormStartPosition.CenterScreen;

            int w = ClientSize.Width - 24, y = 12;

            GroupBox gSrc = new GroupBox();
            gSrc.Text = "1.  Source disk  (copy FROM - this disk is only read)";
            gSrc.SetBounds(12, y, w, 170); gSrc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbSrc = NewCombo(gSrc);
            lvSrc = NewList(gSrc, new string[] { "#", "Type", "Drive", "File system", "Label", "Size", "Used" }, new int[] { 35, 130, 55, 90, 160, 100, 100 });
            Controls.Add(gSrc);
            y += 178;

            GroupBox gDst = new GroupBox();
            gDst.Text = "2.  Destination disk  (copy TO - EVERYTHING on this disk will be ERASED)";
            gDst.ForeColor = Color.FromArgb(160, 30, 30);
            gDst.SetBounds(12, y, w, 170); gDst.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbDst = NewCombo(gDst);
            lvDst = NewList(gDst, new string[] { "#", "Type", "Size after clone", "How it is copied" }, new int[] { 35, 130, 130, 420 });
            Controls.Add(gDst);
            y += 178;

            chkExpand = new CheckBox();
            chkExpand.Text = "Use all the space on the destination (grow the main partition when the destination is larger)";
            chkExpand.Checked = true; chkExpand.SetBounds(16, y, 640, 22);
            chkExpand.CheckedChanged += delegate { Replan(); };
            Controls.Add(chkExpand);
            y += 24;
            chkBoot = new CheckBox();
            chkBoot.Text = "Make the clone bootable (update the boot configuration on the cloned disk)";
            chkBoot.Checked = true; chkBoot.SetBounds(16, y, 640, 22);
            Controls.Add(chkBoot);
            y += 28;

            lblPlan = new Label();
            lblPlan.SetBounds(16, y, w - 8, 36); lblPlan.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblPlan);
            y += 40;

            btnRefresh = NewButton("Refresh disks", 12, y, 120);
            btnRefresh.Click += delegate { LoadDisks(); };
            btnStart = NewButton("Start clone", 144, y, 140);
            btnStart.Font = new Font(Font, FontStyle.Bold);
            btnStart.Click += delegate { StartClone(); };
            btnCancel = NewButton("Cancel", 296, y, 100);
            btnCancel.Enabled = false;
            btnCancel.Click += delegate
            {
                if (prog != null && MessageBox.Show(this, "Stop the clone? The destination disk will be left incomplete and unusable until you clone again.",
                    "Disk Cloner", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                { prog.Cancel = true; btnCancel.Enabled = false; }
            };
            y += 38;

            bar = new ProgressBar();
            bar.SetBounds(12, y, w, 22); bar.Maximum = 10000; bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(bar);
            y += 26;
            lblProg = new Label();
            lblProg.SetBounds(12, y, w, 18); lblProg.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblProg);
            y += 20;
            lblCur = new Label();
            lblCur.SetBounds(12, y, w, 18); lblCur.AutoEllipsis = true; lblCur.ForeColor = SystemColors.GrayText;
            lblCur.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblCur);
            y += 24;

            txtLog = new TextBox();
            txtLog.Multiline = true; txtLog.ReadOnly = true; txtLog.ScrollBars = ScrollBars.Vertical; txtLog.WordWrap = false;
            txtLog.Font = new Font("Consolas", 8.5f); txtLog.BackColor = SystemColors.Window;
            txtLog.SetBounds(12, y, w, ClientSize.Height - y - 12);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(txtLog);

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 500;
            timer.Tick += delegate { UpdateProgress(); };

            try
            {
                string path = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "DiskCloner.log");
                logFile = new StreamWriter(path, true, Encoding.UTF8);
                logFile.AutoFlush = true;
            }
            catch { }

            Load += delegate { Log("Disk Cloner started. Log file: DiskCloner.log (next to the program)."); LoadDisks(); };
            FormClosing += OnClosing;
        }

        ComboBox NewCombo(Control parent)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.SetBounds(12, 22, parent.Width - 24, 24);
            c.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c.SelectedIndexChanged += delegate { if (!loading) Replan(); };
            parent.Controls.Add(c);
            return c;
        }

        ListView NewList(Control parent, string[] cols, int[] widths)
        {
            ListView l = new ListView();
            l.View = View.Details; l.FullRowSelect = true; l.GridLines = true; l.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            l.ForeColor = SystemColors.WindowText;
            l.SetBounds(12, 52, parent.Width - 24, parent.Height - 62);
            l.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            for (int i = 0; i < cols.Length; i++) l.Columns.Add(cols[i], widths[i]);
            parent.Controls.Add(l);
            return l;
        }

        Button NewButton(string text, int x, int y, int width)
        {
            Button b = new Button();
            b.Text = text; b.SetBounds(x, y, width, 30);
            Controls.Add(b);
            return b;
        }

        void Log(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
            try { if (logFile != null) lock (logFile) logFile.WriteLine(DateTime.Now.ToString("yyyy-MM-dd ") + line); } catch { }
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<string>(AppendLine), line); } catch { } }
            else AppendLine(line);
        }

        void AppendLine(string line)
        {
            if (txtLog.TextLength > 400000) txtLog.Text = txtLog.Text.Substring(200000);
            txtLog.AppendText(line + "\r\n");
        }

        static string DiskText(DiskInfo d)
        {
            string s = "Disk " + d.Number + "   " + d.Name + "   " + Engine.Fmt(d.Size) + "   " + d.Bus;
            if (d.IsBoot || d.IsSystem) s += "   [Windows is running from this disk]";
            if (d.IsOffline) s += "   [offline]";
            return s;
        }

        void LoadDisks()
        {
            loading = true;
            try
            {
                Cursor = Cursors.WaitCursor;
                disks = Engine.ListDisks();
                cbSrc.Items.Clear(); cbDst.Items.Clear(); srcList.Clear(); dstList.Clear();
                int srcSel = -1;
                foreach (DiskInfo d in disks)
                {
                    srcList.Add(d); cbSrc.Items.Add(DiskText(d));
                    if (d.IsBoot && srcSel < 0) srcSel = srcList.Count - 1;
                    if (!d.IsBoot && !d.IsSystem) { dstList.Add(d); cbDst.Items.Add(DiskText(d)); }
                    Log(DiskText(d) + "   serial " + d.Serial + (d.Error != null ? "   ERROR: " + d.Error : ""));
                    foreach (PartInfo p in d.Parts)
                        Log("    part " + p.Index + "  " + p.Kind + "  offset " + p.Offset + "  size " + p.Length + "  " +
                            (p.Letter != '\0' ? p.Letter + ":" : "-") + "  " + p.Fs + "  used " + (p.HasUsage ? Engine.Fmt(p.Used) : "?"));
                }
                if (cbSrc.Items.Count > 0) cbSrc.SelectedIndex = srcSel >= 0 ? srcSel : 0;
                if (cbDst.Items.Count == 1) cbDst.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                Log("Could not list disks: " + ex.Message);
                MessageBox.Show(this, "Could not list disks:\r\n" + ex.Message, "Disk Cloner", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { loading = false; Cursor = Cursors.Default; }
            Replan();
        }

        void Replan()
        {
            if (worker != null) return;
            DiskInfo s = cbSrc.SelectedIndex >= 0 ? srcList[cbSrc.SelectedIndex] : null;
            DiskInfo d = cbDst.SelectedIndex >= 0 ? dstList[cbDst.SelectedIndex] : null;

            lvSrc.Items.Clear();
            if (s != null)
                foreach (PartInfo p in s.Parts)
                    lvSrc.Items.Add(new ListViewItem(new string[] { p.Index.ToString(), p.Kind, p.Letter != '\0' ? p.Letter + ":" : "", p.Fs, p.Label,
                        Engine.Fmt(p.Length), p.HasUsage ? Engine.Fmt(p.Used) : "" }));

            lvDst.Items.Clear();
            plan = null;
            if (d == null && dstList.Count == 0)
            {
                SetPlanText("No destination disk found. Connect the external SSD and press Refresh disks.", true);
                btnStart.Enabled = false; return;
            }
            ClonePlan pl = Engine.BuildPlan(s, d, chkExpand.Checked);
            if (pl.Error != null) { SetPlanText(pl.Error, true); btnStart.Enabled = false; return; }
            plan = pl;
            int n = 1;
            foreach (PlanItem it in pl.Items)
            {
                string how = it.Method == Method.Skip ? "Re-created empty (nothing to copy)" :
                    it.Method == Method.Raw ? "Exact sector-by-sector copy" :
                    "File copy from a snapshot of " + it.Src.Letter + ":  (" + Engine.Fmt(it.Src.Used) + " of data)";
                lvDst.Items.Add(new ListViewItem(new string[] { (n++).ToString(), it.Src.Kind, Engine.Fmt(it.NewLength), how }));
            }
            int existing = d.Parts.Count;
            SetPlanText("Ready. About " + Engine.Fmt(pl.TotalBytes) + " will be copied to Disk " + d.Number + " (" + d.Name + ")." +
                (existing > 0 ? "  Its " + existing + " existing partition(s) will be erased." : ""), false);
            btnStart.Enabled = true;
        }

        void SetPlanText(string s, bool error)
        {
            lblPlan.Text = s;
            lblPlan.ForeColor = error ? Color.FromArgb(180, 30, 30) : Color.FromArgb(20, 110, 40);
        }

        bool ConfirmErase()
        {
            DiskInfo d = plan.Dst;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("You are about to ERASE this disk completely:");
            sb.AppendLine();
            sb.AppendLine("    Disk " + d.Number + ":  " + d.Name + "  (" + Engine.Fmt(d.Size) + ", " + d.Bus + ")");
            foreach (PartInfo p in d.Parts)
                sb.AppendLine("        - " + p.Kind + ", " + Engine.Fmt(p.Length) + (p.Letter != '\0' ? ", drive " + p.Letter + ":" : "") + (p.Label != "" ? " \"" + p.Label + "\"" : ""));
            sb.AppendLine();
            sb.AppendLine("and replace its contents with a clone of:");
            sb.AppendLine();
            sb.AppendLine("    Disk " + plan.Src.Number + ":  " + plan.Src.Name + "  (" + Engine.Fmt(plan.Src.Size) + ")");
            sb.AppendLine();
            sb.AppendLine("Close other programs first - files saved after the clone starts are not included.");
            sb.AppendLine();
            sb.Append("Type  ERASE  to continue:");

            using (Form f = new Form())
            {
                f.Text = "Confirm - destination will be erased";
                f.Font = Font; f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = false; f.MinimizeBox = false;
                f.StartPosition = FormStartPosition.CenterParent; f.ClientSize = new Size(560, 400);
                Label l = new Label(); l.Text = sb.ToString(); l.SetBounds(16, 14, 528, 300);
                TextBox t = new TextBox(); t.SetBounds(16, 320, 200, 24);
                Button ok = new Button(); ok.Text = "Erase and clone"; ok.SetBounds(310, 356, 130, 30); ok.Enabled = false; ok.DialogResult = DialogResult.OK;
                Button no = new Button(); no.Text = "Cancel"; no.SetBounds(450, 356, 94, 30); no.DialogResult = DialogResult.Cancel;
                t.TextChanged += delegate { ok.Enabled = t.Text.Trim() == "ERASE"; };
                f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(ok); f.Controls.Add(no);
                f.AcceptButton = ok; f.CancelButton = no;
                return f.ShowDialog(this) == DialogResult.OK;
            }
        }

        void StartClone()
        {
            if (plan == null || worker != null) return;
            if (!ConfirmErase()) return;

            ClonePlan pl = plan;
            bool boot = chkBoot.Checked;
            prog = new Progress();
            prog.TotalBytes = pl.TotalBytes;
            prog.LogSink = Log;
            samples.Clear();
            started = DateTime.UtcNow;
            SetBusy(true);
            Log("================ Clone started: disk " + pl.Src.Number + " (" + pl.Src.Name + ") -> disk " + pl.Dst.Number + " (" + pl.Dst.Name + ") ================");
            foreach (PlanItem it in pl.Items)
                Log("  plan: part " + it.Src.Index + " " + it.Src.Kind + " " + it.Method + "  new offset " + it.NewOffset + "  new size " + it.NewLength);

            Progress pr = prog;
            worker = new Thread(delegate()
            {
                string result = null; Exception error = null;
                try { result = Engine.Run(pl, boot, pr); }
                catch (Exception ex) { error = ex; }
                try { BeginInvoke(new Action(delegate { Finished(result, error, pr); })); } catch { }
            }, 64 * 1024 * 1024);
            worker.IsBackground = true;
            worker.Start();
            timer.Start();
        }

        void SetBusy(bool busy)
        {
            cbSrc.Enabled = cbDst.Enabled = chkExpand.Enabled = chkBoot.Enabled = btnRefresh.Enabled = btnStart.Enabled = !busy;
            btnCancel.Enabled = busy;
        }

        static string Span(TimeSpan t)
        {
            if (t.TotalHours >= 1) return (int)t.TotalHours + " h " + t.Minutes + " min";
            if (t.TotalMinutes >= 1) return t.Minutes + " min " + t.Seconds + " s";
            return t.Seconds + " s";
        }

        void UpdateProgress()
        {
            Progress p = prog;
            if (p == null) return;
            long done = Interlocked.Read(ref p.DoneBytes), total = Math.Max(1, p.TotalBytes);
            double frac = Math.Min(1.0, done / (double)total);
            bar.Value = (int)(frac * 10000);

            DateTime now = DateTime.UtcNow;
            samples.Enqueue(new KeyValuePair<DateTime, long>(now, done));
            while (samples.Count > 2 && (now - samples.Peek().Key).TotalSeconds > 20) samples.Dequeue();
            KeyValuePair<DateTime, long> first = samples.Peek();
            double secs = (now - first.Key).TotalSeconds;
            double speed = secs > 1 ? (done - first.Value) / secs : 0;

            string s = p.Phase + "   -   " + (frac * 100).ToString("0.0") + "%   " + Engine.Fmt(done) + " of ~" + Engine.Fmt(total);
            if (speed > 0)
            {
                s += "   " + (speed / 1048576.0).ToString("0") + " MB/s";
                if (done < total) s += "   about " + Span(TimeSpan.FromSeconds((total - done) / speed)) + " left";
            }
            s += "   elapsed " + Span(now - started);
            long files = p.Files, errs = Interlocked.Read(ref p.Errors);
            if (files > 0) s += "   " + files.ToString("N0") + " files";
            if (errs > 0) s += "   " + errs.ToString("N0") + " errors";
            lblProg.Text = s;
            lblCur.Text = p.Current;
            Text = "Disk Cloner - " + (frac * 100).ToString("0") + "%";
        }

        void Finished(string result, Exception error, Progress p)
        {
            timer.Stop();
            UpdateProgress();
            worker = null; prog = null;
            Text = "Disk Cloner";
            lblCur.Text = "";
            string took = Span(DateTime.UtcNow - started);
            if (error == null)
            {
                bar.Value = bar.Maximum;
                Log("================ Clone finished in " + took + " ================");
                lblProg.Text = "Clone finished in " + took + ".";
                string msg = "Clone finished in " + took + ".\r\n\r\n" + result + "\r\n" +
                    "To start the PC from the clone, pick the external SSD in the firmware boot menu, or install it in place of the original drive.\r\n\r\n" +
                    "Notes:\r\n- The clone is not BitLocker-encrypted; turn encryption on again after booting from it if you use it.\r\n" +
                    "- If any file errors are listed in the log, check those files.";
                MessageBox.Show(this, msg, "Disk Cloner", MessageBoxButtons.OK, Interlocked.Read(ref p.Errors) > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            else if (error is OperationCanceledException)
            {
                Log("================ Clone cancelled after " + took + " ================");
                lblProg.Text = "Cancelled. The destination disk is incomplete.";
            }
            else
            {
                Log("================ Clone FAILED after " + took + ": " + error.Message + " ================");
                Log(error.ToString());
                lblProg.Text = "Failed: " + error.Message;
                MessageBox.Show(this, "The clone failed:\r\n\r\n" + error.Message + "\r\n\r\nDetails are in DiskCloner.log next to the program.",
                    "Disk Cloner", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            SetBusy(false);
            LoadDisks();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (worker == null) return;
            e.Cancel = true;
            MessageBox.Show(this, "A clone is running. Press Cancel first and wait for it to stop.", "Disk Cloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
