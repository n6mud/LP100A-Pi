using System;
using System.Drawing;
using System.IO;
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

    MeterWindow()
    {
        Text = "LP100A-Pi";
        ClientSize = new Size(590, 530);
        AutoScaleMode = AutoScaleMode.Dpi;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        bar.Controls.AddRange(new Control[] { new Label { Text = "Pi host:port", AutoSize = true }, host, connect, relay });
        readings.Columns.Add("Reading", 250);
        readings.Columns.Add("Value", 260);
        for (int i = 0; i < fields.GetLength(0); i++)
            readings.Items.Add(new ListViewItem(new string[] { fields[i,1], "-" }));
        status.Dock = DockStyle.Bottom;
        Controls.Add(readings);
        Controls.Add(bar);
        Controls.Add(status);
        connect.Click += delegate {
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
                endpoint = address;
                ClearValues("Connecting...");
                timer.Start();
            }
            host.Enabled = endpoint == null;
            connect.Text = endpoint == null ? "Connect" : "Disconnect";
        };
        timer.Tick += async delegate { await RefreshMeter(); };
        FormClosed += delegate { generation++; endpoint = null; timer.Stop(); udp.Close(); };
    }

    void ClearValues(string message)
    {
        foreach (ListViewItem row in readings.Items) row.SubItems[1].Text = "-";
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
