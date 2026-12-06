using System;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

class MeterWindow : Form
{
    readonly TextBox host = new TextBox { Text = "g2.local:8100", Width = 165 };
    readonly CheckBox relay = new CheckBox { Text = "Relay to local UDP 9389", AutoSize = true };
    readonly Button connect = new Button { Text = "Connect" };
    readonly Label status = new Label { Text = "Disconnected", AutoSize = true };
    readonly ListView readings = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    readonly Timer timer = new Timer { Interval = 150 };
    readonly UdpClient udp = new UdpClient();
    const string SettingsKey = @"HKEY_CURRENT_USER\Software\LP100A-Pi";
    bool rememberOnSuccess;
    Uri endpoint;
    int generation;

    static readonly string[,] fields = {
        {"fwdpwr","Forward power (W)"}, {"refpwr","Reflected power (W)"},
        {"swr","SWR"}, {"livepeak","Current TX peak (W)"}, {"peakpwr","Last TX peak (W)"},
        {"z","Impedance (ohms)"}, {"phase","Phase (degrees)"}, {"dbm","Power (dBm)"},
        {"r","Resistance (ohms)"}, {"x","Reactance (ohms)"}, {"powermode","Meter power mode"},
        {"highswr","High SWR"}, {"swralarmsetting","Meter alarm SWR (999 = off)"},
        {"comport","Pi serial port"}, {"sender","Sender"}, {"author","Author"},
        {"sw-version","Service version"}, {"demomode","Demo mode"}
    };

    readonly MeterFace face = new MeterFace();
    readonly Form details = new Form { Text = "LP100A / Meter details", ClientSize = new Size(550, 430) };

    readonly FlowLayoutPanel menu = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
    readonly FlowLayoutPanel bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
    bool setupWasVisible;
    bool wasMaximized;
    Rectangle previousRestoreBounds;

    MeterWindow()
    {
        try {
            string saved = Microsoft.Win32.Registry.GetValue(SettingsKey, "LastHost", null) as string;
            if (!string.IsNullOrWhiteSpace(saved)) host.Text = saved;
        } catch (System.Security.SecurityException) { }
          catch (UnauthorizedAccessException) { }
          catch (IOException) { }
        Text = "LP100A-Pi";
        ClientSize = new Size(540, 460);
        MinimumSize = new Size(300, 330);
        BackColor = Color.FromArgb(10, 14, 17);
        ForeColor = Color.WhiteSmoke;
        Font = new Font("Segoe UI", 9);
        var setup = MenuButton("Setup");
        var top = MenuButton("On top");
        var reset = MenuButton("Reconnect");
        var inspect = MenuButton("Details");
        var fullScreen = MenuButton("Full screen (F11)");
        fullScreen.Click += delegate { ToggleMeterOnly(); };
        face.DoubleClick += delegate { ToggleMeterOnly(); };
        menu.Controls.AddRange(new Control[] { setup, top, reset, inspect, fullScreen });
        AutoScaleMode = AutoScaleMode.Dpi;
        bar.Controls.AddRange(new Control[] { new Label { Text = "Pi host:port", AutoSize = true }, host, connect, relay });
        readings.Columns.Add("Reading", 250);
        readings.Columns.Add("Value", 260);
        for (int i = 0; i < fields.GetLength(0); i++)
            readings.Items.Add(new ListViewItem(new string[] { fields[i,1], "-" }));
        details.Controls.Add(readings);
        details.FormClosing += delegate(object sender, FormClosingEventArgs e) {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; details.Hide(); }
        };
        setup.Click += delegate { bar.Visible = !bar.Visible; };
        top.Click += delegate { TopMost = !TopMost; top.ForeColor = TopMost ? Color.Aqua : Color.WhiteSmoke; };
        reset.Click += delegate { if (endpoint != null) ToggleConnection(); ToggleConnection(); };
        inspect.Click += delegate { if (details.Visible) details.Activate(); else details.Show(this); };
        connect.UseVisualStyleBackColor = true;
        connect.ForeColor = Color.Black;
        status.AutoSize = false;
        status.Height = 28;
        status.Padding = new Padding(10, 4, 0, 0);
        status.ForeColor = Color.Silver;
        status.Dock = DockStyle.Bottom;
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        viewport.Controls.Add(face);
        viewport.SizeChanged += delegate {
            int minimumHeight = viewport.Width < 500 ? 365 : 240;
            face.Height = Math.Max(minimumHeight, viewport.ClientSize.Height);
        };
        Controls.Add(viewport);
        Controls.Add(bar);
        Controls.Add(menu);
        Controls.Add(status);
        connect.Click += delegate { ToggleConnection(); };
        relay.CheckedChanged += delegate { face.UpdateSample(face.Sample, relay.Checked); };
        timer.Tick += async delegate { await RefreshMeter(); };
        FormClosed += delegate { generation++; endpoint = null; timer.Stop(); udp.Close(); };
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.F11 || (face.MeterOnly && keyData == Keys.Escape)) {
            ToggleMeterOnly();
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    void ToggleMeterOnly()
    {
        Rectangle bounds = Bounds;
        SuspendLayout();
        face.MeterOnly = !face.MeterOnly;
        if (face.MeterOnly) {
            setupWasVisible = bar.Visible;
            wasMaximized = WindowState == FormWindowState.Maximized;
            previousRestoreBounds = RestoreBounds;
            if (wasMaximized) WindowState = FormWindowState.Normal;
        }
        menu.Visible = status.Visible = !face.MeterOnly;
        bar.Visible = !face.MeterOnly && setupWasVisible;
        FormBorderStyle = face.MeterOnly ? FormBorderStyle.None : FormBorderStyle.Sizable;
        if (!face.MeterOnly && wasMaximized) {
            Bounds = previousRestoreBounds;
            WindowState = FormWindowState.Maximized;
        } else {
            Bounds = bounds;
        }
        ResumeLayout(true);
        face.Invalidate();
    }

    void ToggleConnection()
    {
            generation++;
            if (endpoint != null) {
                endpoint = null;
                timer.Stop();
                ClearValues("Disconnected");
            } else {
                Uri address;
                if (!Uri.TryCreate("http://" + host.Text.Trim() + "/meter.xml", UriKind.Absolute, out address)
                    || address.AbsolutePath != "/meter.xml") {
                    ClearValues("Enter the Pi hostname or IP and port.");
                    return;
                }
                rememberOnSuccess = true;
                endpoint = address;
                ClearValues("Connecting...");
                timer.Start();
            }
            host.Enabled = endpoint == null;
            connect.Text = endpoint == null ? "Connect" : "Disconnect";
    }

    static Button MenuButton(string name)
    {
        var button = new Button { Text = name, FlatStyle = FlatStyle.Flat, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Height = 32, ForeColor = Color.WhiteSmoke, BackColor = Color.FromArgb(25, 32, 37) };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    void ClearValues(string message)
    {
        foreach (ListViewItem row in readings.Items) row.SubItems[1].Text = "-";
        face.UpdateSample(null, relay.Checked);
        status.Text = message;
    }

    async Task RefreshMeter()
    {
        timer.Stop();
        int requestGeneration = generation;
        try {
            var request = (HttpWebRequest)WebRequest.Create(endpoint);
            request.Proxy = null;
            byte[] packet = await Task.Run(() => {
                request.Timeout = 1500;
                request.ReadWriteTimeout = 1500;
                using (var response = request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var buffer = new MemoryStream()) {
                    stream.CopyTo(buffer);
                    return buffer.ToArray();
                }
            });
            if (generation != requestGeneration) return;
            XElement root;
            using (var buffer = new MemoryStream(packet)) root = XElement.Load(buffer);
            if (root.Name != "LP100A") throw new InvalidDataException("Unexpected meter response");
            for (int i = 0; i < fields.GetLength(0); i++)
                readings.Items[i].SubItems[1].Text = (string)root.Element(fields[i,0]) ?? "-";
            if (rememberOnSuccess) {
                rememberOnSuccess = false;
                try {
                    Microsoft.Win32.Registry.SetValue(SettingsKey, "LastHost", endpoint.Authority);
                } catch (System.Security.SecurityException) { }
                  catch (UnauthorizedAccessException) { }
                  catch (IOException) { }
            }
            face.UpdateSample(root, relay.Checked);
            status.Text = "Live   " + DateTime.Now.ToLongTimeString();
            if (relay.Checked) udp.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, 9389));
        } catch (Exception error) {
            if (generation == requestGeneration) ClearValues("Retrying - " + error.Message);
        } finally {
            if (generation == requestGeneration && endpoint != null) timer.Start();
        }
    }

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new MeterWindow());
    }
}

sealed class MeterFace : Panel
{
    public bool MeterOnly { get; set; }
    public XElement Sample { get; private set; }
    bool relay;
    static readonly Color Cyan = Color.FromArgb(50, 242, 232);
    static readonly Color Muted = Color.FromArgb(151, 178, 184);
    static readonly Color Amber = Color.FromArgb(255, 187, 80);

    public MeterFace()
    {
        Dock = DockStyle.Top;
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.FromArgb(5, 12, 15);
    }

    public void UpdateSample(XElement sample, bool relayEnabled)
    {
        Sample = sample;
        relay = relayEnabled;
        Invalidate();
    }

    string Value(string key)
    {
        return Sample == null ? "---" : (string)Sample.Element(key) ?? "---";
    }

    static void Print(Graphics g, string value, float size, Color color, int x, int y, int width, bool right)
    {
        using (var font = new Font("Consolas", size, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var ink = new SolidBrush(color))
        using (var format = new StringFormat { Alignment = right ? StringAlignment.Far : StringAlignment.Near,
            FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
            g.DrawString(value, font, ink, new RectangleF(x, y, width, size * 1.65f), format);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        if (Width < 1 || Height < 1) return;
        bool compact = Width < 500;
        int layoutWidth = compact ? 400 : 640;
        int layoutHeight = compact ? 490 : 360;
        float zoom = Math.Min(Width / (float)layoutWidth, Height / (float)layoutHeight);
        g.TranslateTransform((Width - layoutWidth * zoom) / 2, 0);
        g.ScaleTransform(zoom, zoom);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var backdrop = new LinearGradientBrush(new Rectangle(0, 0, layoutWidth, layoutHeight),
            Color.FromArgb(13, 31, 36), BackColor, 85f))
            g.FillRectangle(backdrop, 0, 0, layoutWidth, layoutHeight);
        if (!MeterOnly) Print(g, "LP-100A", 18, Color.WhiteSmoke, 18, 9, 115, false);
        double watts;
        double.TryParse(Value("fwdpwr"), NumberStyles.Float, CultureInfo.InvariantCulture, out watts);
        double scale = 100;
        while (watts > scale && scale < 1e300) scale *= 10;
        Print(g, scale.ToString("G", CultureInfo.InvariantCulture) + " W", 14, Muted, layoutWidth - 158, 12, 140, true);
        for (int i = 0; i < 60; i++) {
            var color = watts / scale > i / 60.0 ? (i >= 48 ? Amber : Cyan) : Color.FromArgb(36, 64, 69);
            using (var ink = new SolidBrush(color)) g.FillRectangle(ink, 20 + (layoutWidth - 40) * i / 60f, 38, (layoutWidth - 40) / 60f - 2, 8);
        }
        string[] labels = { "FWD", "REF", "SWR" };
        string[] keys = { "fwdpwr", "refpwr", "swr" };
        for (int i = 0; i < labels.Length; i++) {
            int y = 53 + 48 * i;
            Color ink = i == 2 && Value("highswr") == "true" ? Amber : Cyan;
            Print(g, labels[i], 29, ink, 16, y + 5, 95, false);
            Print(g, Value(keys[i]), 37, ink, 113, y, 228, true);
            Print(g, i == 2 ? ":1" : "W", 19, Muted, 349, y + 14, 46, false);
            using (var pen = new Pen(Color.FromArgb(38, 82, 86))) g.DrawLine(pen, 20, y + 47, 389, y + 47);
        }
        Color red = Color.FromArgb(255, 92, 94);
        int peakX = compact ? 19 : 426;
        int valueX = compact ? 158 : 424;
        Print(g, "TX PEAK", 14, Muted, peakX, compact ? 207 : 62, 190, false);
        Print(g, Value("livepeak") + " W", 23, Cyan, valueX, compact ? 201 : 80, 199, compact);
        Print(g, "LAST TX MAX", 14, red, peakX, compact ? 238 : 123, 190, false);
        Print(g, Value("peakpwr") + " W", 23, red, valueX, compact ? 232 : 141, 199, compact);

        string[] secondary = { "Z", "Ph", "dBm", "R", "X" };
        string[] fields = { "z", "phase", "dbm", "r", "x" };
        string[] units = { " Ω", "°", "", " Ω", " Ω" };
        for (int i = 0; i < fields.Length; i++) {
            int x = compact ? 19 : 19 + 205 * (i % 3);
            int y = compact ? 268 + 27 * i : 212 + 35 * (i / 3);
            Print(g, secondary[i], 16, Muted, x, y + 3, 48, false);
            Print(g, Value(fields[i]) + units[i], 21, Cyan, compact ? 157 : x + 47, y, compact ? 200 : 150, compact);
        }
        int footer = compact ? 413 : 291;
        using (var pen = new Pen(Color.FromArgb(53, 77, 82))) g.DrawLine(pen, 19, footer, layoutWidth - 21, footer);
        Print(g, "PI SERIAL", 13, Muted, 19, footer + 11, 145, false);
        Print(g, Value("comport"), 15, Sample == null ? Muted : Cyan, compact ? 101 : 19, footer + (compact ? 9 : 32), compact ? 285 : 355, false);
        Print(g, "UDP OUT", 13, Muted, compact ? 19 : 395, footer + (compact ? 40 : 11), 200, false);
        Print(g, relay ? "127.0.0.1:9389" : "Off", 15, relay ? Amber : Muted, compact ? 101 : 395, footer + (compact ? 38 : 32), 228, false);
    }
}
