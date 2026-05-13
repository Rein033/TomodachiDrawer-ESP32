using System.IO.Ports;

namespace TomodachiDrawer.UI.Avalonia;

/// <summary>
/// Finds the ESP32 serial port (upload mode) and transfers TDLD data to it.
///
/// Upload protocol (binary, mirrors firmware):
///   PC -> ESP32:  [uint32 LE: file_size]  [file_size bytes: tdld_data]
///   ESP32 -> PC:  "OK\n"        on success
///                 "ERR:...\n"   on failure
///
/// To enter upload mode on the ESP32-S3-Zero: hold the BOOT button while
/// plugging in (or while pressing RESET), then release once the LED turns blue.
/// </summary>
internal static class ESP32Flasher
{
    // Upload mode VID:PID — Espressif default CDC, recognised by all OSes
    // without extra drivers.  Matches the device presented by the firmware
    // when BOOT is held at startup.
    private const int ESP32_UPLOAD_VID = 0x303A;
    private const int ESP32_UPLOAD_PID = 0x1001;

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>Returns the OS serial-port name (e.g. "COM3", "/dev/ttyACM0")
    /// of an ESP32 currently in upload mode, or null if not found.</summary>
    public static string? FindESP32Port()
    {
        if (OperatingSystem.IsWindows())
            return FindPortWindows(ESP32_UPLOAD_VID, ESP32_UPLOAD_PID);
        if (OperatingSystem.IsLinux())
            return FindPortLinux(ESP32_UPLOAD_VID, ESP32_UPLOAD_PID);
        if (OperatingSystem.IsMacOS())
            return FindPortMacOS(ESP32_UPLOAD_VID, ESP32_UPLOAD_PID);
        return null;
    }

    /// <summary>Sends <paramref name="tdldData"/> to the ESP32 over CDC serial.
    /// Returns true on success.</summary>
    public static async Task<bool> UploadTDLDAsync(string portName, byte[] tdldData,
                                                    Action<string>? log = null)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var port = new SerialPort(portName, 921600, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout  = 15_000,
                    WriteTimeout = 15_000,
                    NewLine      = "\n"
                };
                port.Open();

                log?.Invoke($"Opened {portName}. Sending {tdldData.Length} bytes…");

                // 4-byte little-endian file size, then data
                var sizeBytes = BitConverter.GetBytes((uint)tdldData.Length);
                if (!BitConverter.IsLittleEndian) Array.Reverse(sizeBytes);
                port.Write(sizeBytes, 0, 4);
                port.Write(tdldData, 0, tdldData.Length);

                log?.Invoke("Data sent. Waiting for acknowledgement…");
                var response = port.ReadLine().Trim();

                if (response == "OK")
                {
                    log?.Invoke("ESP32 acknowledged — upload complete.");
                    return true;
                }
                log?.Invoke($"ESP32 returned: {response}");
                return false;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Upload failed: {ex.Message}");
                return false;
            }
        });
    }

    // ── Platform-specific serial-port detection ────────────────────────────────

    private static string? FindPortWindows(int vid, int pid)
    {
        // Walk HKLM\SYSTEM\CurrentControlSet\Enum\USB\VID_XXXX&PID_XXXX\*\Device Parameters
        // to read PortName.  No WMI or external dependencies required.
        try
        {
            using var usbKey = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usbKey == null) return null;

            string targetPrefix = $"VID_{vid:X4}&PID_{pid:X4}";

            foreach (var subName in usbKey.GetSubKeyNames())
            {
                if (!subName.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                using var devKey = usbKey.OpenSubKey(subName);
                if (devKey == null) continue;

                foreach (var instanceName in devKey.GetSubKeyNames())
                {
                    using var instanceKey = devKey.OpenSubKey(instanceName);
                    using var paramsKey   = instanceKey?.OpenSubKey("Device Parameters");
                    if (paramsKey?.GetValue("PortName") is string portName)
                        return portName; // e.g. "COM3"
                }
            }
        }
        catch { /* registry inaccessible — fall through */ }
        return null;
    }

    private static string? FindPortLinux(int vid, int pid)
    {
        // Enumerate /sys/class/tty/ttyACM* and check VID/PID via sysfs,
        // three directory levels up from the tty device node.
        try
        {
            foreach (var ttyDir in Directory.GetDirectories("/sys/class/tty", "ttyACM*"))
            {
                var vendorFile  = Path.Combine(ttyDir, "device", "..", "..", "..", "idVendor");
                var productFile = Path.Combine(ttyDir, "device", "..", "..", "..", "idProduct");

                if (!File.Exists(vendorFile) || !File.Exists(productFile)) continue;

                if (int.TryParse(File.ReadAllText(vendorFile).Trim(),
                                 System.Globalization.NumberStyles.HexNumber,
                                 null, out int foundVid) &&
                    int.TryParse(File.ReadAllText(productFile).Trim(),
                                 System.Globalization.NumberStyles.HexNumber,
                                 null, out int foundPid) &&
                    foundVid == vid && foundPid == pid)
                {
                    return $"/dev/{Path.GetFileName(ttyDir)}";
                }
            }
        }
        catch { /* /sys unavailable */ }
        return null;
    }

    private static string? FindPortMacOS(int vid, int pid)
    {
        // Use 'system_profiler SPUSBDataType -json' to enumerate USB devices
        // and find the one with matching VID/PID, then return its bsd_name.
        try
        {
            using var proc = new System.Diagnostics.Process();
            proc.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName               = "system_profiler",
                Arguments              = "SPUSBDataType -json",
                RedirectStandardOutput = true,
                UseShellExecute        = false,
                CreateNoWindow         = true
            };
            proc.Start();
            var json = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();

            // Simple line-based scan so we don't need a JSON dependency.
            // system_profiler groups vendor_id / product_id / bsd_name per device block.
            string? bsdName = null;
            bool vidMatch   = false;
            bool pidMatch   = false;

            foreach (var rawLine in json.Split('\n'))
            {
                var line = rawLine.Trim().Trim('"', ',');

                if (line.Contains("\"bsd_name\"") && line.Contains("tty"))
                {
                    var parts = line.Split(':');
                    if (parts.Length >= 2)
                        bsdName = parts[1].Trim().Trim('"');
                }
                else if (line.Contains("\"vendor_id\""))
                {
                    var parts = line.Split(':');
                    if (parts.Length >= 2 &&
                        int.TryParse(parts[1].Trim().Trim('"').Replace("0x", ""),
                                     System.Globalization.NumberStyles.HexNumber,
                                     null, out int v))
                        vidMatch = (v == vid);
                }
                else if (line.Contains("\"product_id\""))
                {
                    var parts = line.Split(':');
                    if (parts.Length >= 2 &&
                        int.TryParse(parts[1].Trim().Trim('"').Replace("0x", ""),
                                     System.Globalization.NumberStyles.HexNumber,
                                     null, out int p))
                        pidMatch = (p == pid);
                }

                // A closing brace marks the end of a device block
                if (line is "}" or "},")
                {
                    if (vidMatch && pidMatch && bsdName != null)
                        return $"/dev/{bsdName}";
                    bsdName  = null;
                    vidMatch = false;
                    pidMatch = false;
                }
            }
        }
        catch { /* system_profiler unavailable */ }
        return null;
    }
}
