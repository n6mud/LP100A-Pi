# LP100A-Pi

Connect the LP-100A serial adapter to the Apache Labs G2 CM4. The Pi polls the meter every 150 ms and serves readings over the station LAN. Multiple Windows PCs can connect.

## Install on the G2

Copy this repository to the Pi or clone it using a GitHub account with access. From its directory run:

```sh
sudo apt-get install python3-serial
sudo install -Dm644 bridge.py /opt/lp100a/bridge.py
sudo install -m644 lp100a.service /etc/systemd/system/lp100a.service
sudo install -m644 lp100a.conf /etc/default/lp100a
ls -l /dev/serial/by-id/
sudo nano /etc/default/lp100a
```

Set DEVICE to the adapter path shown above, or use its tty device such as /dev/ttyUSB0. Set BAUD to match the meter (default 115200, 8N1). Give this service exclusive use of the serial port. RESET_SWR=0 holds the last SWR above 1 after TX. RESET_SWR=1 clears the idle display.

```sh
sudo systemctl daemon-reload
sudo systemctl enable --now lp100a.service
```

Run the `enable --now` command only once. It starts the service immediately and configures the Pi to start it automatically on every boot until you disable it. To verify the boot setting, run `systemctl is-enabled lp100a.service` and check that it prints `enabled`.

```sh
systemctl status lp100a.service
curl -i http://localhost:8100/meter.xml
hostname -I
```

A 200 response contains readings. A 503 means the service is waiting for a valid frame. Check the serial path, baud rate and permissions with `journalctl -u lp100a -n 30`. The service retries disconnected adapters. Restart it after configuration changes with `sudo systemctl restart lp100a`. TCP port 8100 serves read-only HTTP without authentication for the station LAN.

## Connect from Windows

Run **LP100A-Pi.exe** (.NET Framework 4.5 or later). Enter the Pi hostname or IP and port, for example `192.168.1.50:8100`, and click **Connect**. The client clears stale readings and retries automatically. Current TX peak tracks the active transmission. Last TX peak holds the maximum from the last completed transmission.

For the N6MUD Station Bridge and Thetis setup, enable **Relay to local UDP 9389** on one client on the station PC. It sends displayed XML samples to 127.0.0.1:9389, where Station Bridge forwards them to Thetis on 9388. Close the old Windows serial bridge when switching over. Leave relay unchecked for display-only PCs.

## Rebuild the Windows client

From the repository in Windows PowerShell:

```powershell
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe /win32icon:images/radio.ico /out:LP100A-Pi.exe /r:System.Xml.Linq.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll MeterWindow.cs
```

The Pi service and Windows client are independent implementations based on inspection of the installed OE3IDE bridge version 1.0.11. [Original bridge by OE3IDE](https://www.oe3ide.com/lp100-udp-bridge/)
