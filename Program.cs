using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

public class Program : Window
{
    static readonly Guid Service = new("65786365-6c70-6f69-6e74-2e636f6d0000");
    static readonly Guid Notify  = new("65786365-6c70-6f69-6e74-2e636f6d0001");
    static readonly Guid Write   = new("65786365-6c70-6f69-6e74-2e636f6d0002");
    static readonly Guid Raw     = new("65786365-6c70-6f69-6e74-2e636f6d0003");

    // Matched against the advertised name with spaces, dashes and underscores removed.
    static readonly Regex Models = new(
        "LIVE(460NC|670NC|675NC|770NC|780NC|BEAM3|FLEX|PRO2)|TOUR(ONE(?!M[34])|PRO2)|" +
        "TUNE(130|230|770NC|BEAM(?!3)|BUDS|FLEX(?!3))|(VIBE|WAVE)(BUDS|FLEX)2",
        RegexOptions.IgnoreCase);
    static bool IsKnownModel(string name) => Models.IsMatch(Regex.Replace(name, "[ _-]", ""));

    readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new("Consolas") };
    BluetoothLEDevice? device;
    GattDeviceService? service;
    GattCharacteristic? tx;

    [STAThread]
    static void Main() => new Application().Run(new Program());

    Program()
    {
        Title = "JBL BLE test"; Width = 700; Height = 500;
        var bar = new WrapPanel();
        void Button(string text, Func<Task> action)
        {
            var b = new Button { Content = text, Margin = new(4), Padding = new(10, 4, 10, 4) };
            b.Click += async (_, _) =>
            {
                b.IsEnabled = false;
                try { await action(); } catch (Exception ex) { Log(ex.ToString()); }
                b.IsEnabled = true;
            };
            bar.Children.Add(b);
        }
        Button("Connect", Connect);
        Button("ANC On",        () => Send("AA 91 07 10 01 01 02 00 03 00"));
        Button("Ambient Aware", () => Send("AA 91 07 10 01 00 02 01 03 00"));
        Button("TalkThru",      () => Send("AA 91 07 10 01 00 02 00 03 01"));
        Button("ANC Off",       () => Send("AA 91 01 13"));

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(log);
        Content = root;
    }

    void Log(string s) => Dispatcher.BeginInvoke(() =>
    {
        log.AppendText($"{DateTime.Now:HH:mm:ss.fff}  {s}{Environment.NewLine}");
        log.ScrollToEnd();
    });

    void Reset()
    {
        tx = null;
        service?.Dispose(); service = null;
        device?.Dispose(); device = null;
    }

    async Task Connect()
    {
        Reset();
        Log("Looking for paired devices with the JBL service...");
        var known = await DeviceInformation.FindAllAsync(GattDeviceService.GetDeviceSelectorFromUuid(Service));
        foreach (var info in known)
        {
            Log($"Paired candidate: {info.Name}");
            try
            {
                var s = await GattDeviceService.FromIdAsync(info.Id);
                if (s != null && await Open(await BluetoothLEDevice.FromIdAsync(s.Device.DeviceId))) return;
            }
            catch (Exception ex) { Log(ex.Message); }
        }

        Log("Scanning BLE for 15 s...");
        var found = new System.Collections.Concurrent.ConcurrentDictionary<ulong, BluetoothAddressType>();
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, e) =>
        {
            var name = e.Advertisement.LocalName;
            var makers = string.Join(",", e.Advertisement.ManufacturerData.Select(m => m.CompanyId.ToString("X4")));
            if (seen.TryAdd($"{e.BluetoothAddress:X12} {name}", true))
                Log($"Seen {e.BluetoothAddress:X12} '{name}' company=[{makers}] rssi={e.RawSignalStrengthInDBm}");
            if (IsKnownModel(name) || e.Advertisement.ServiceUuids.Contains(Service))
                found[e.BluetoothAddress] = e.BluetoothAddressType;
        };
        watcher.Start();
        await Task.Delay(15000);
        watcher.Stop();

        foreach (var (address, type) in found)
        {
            Log($"Trying {address:X12}");
            try { if (await Open(await BluetoothLEDevice.FromBluetoothAddressAsync(address, type))) return; }
            catch (Exception ex) { Log(ex.Message); }
        }
        Log("No usable device found. Disconnect your phone, take the headphones out of and back into pairing mode, retry.");
    }

    async Task<bool> Open(BluetoothLEDevice? d)
    {
        if (d == null) return false;
        Reset();
        device = d;
        var services = await d.GetGattServicesAsync(BluetoothCacheMode.Uncached);
        Log($"{d.Name}: services {services.Status}: {string.Join(", ", services.Services.Select(s => s.Uuid))}");
        service = services.Services.FirstOrDefault(s => s.Uuid == Service);
        if (service == null)
        {
            Log("JBL command service not found; this model or connection may use another protocol.");
            return false;
        }

        var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        Log($"Characteristics {chars.Status}");
        foreach (var c in chars.Characteristics)
        {
            Log($"  {c.Uuid} [{c.CharacteristicProperties}]");
            if (c.Uuid == Write) tx = c;
            if (c.Uuid != Notify && c.Uuid != Raw) continue;
            c.ValueChanged += (sender, e) =>
                Log($"RX {sender.Uuid.ToString()[^4..]}: {BitConverter.ToString(e.CharacteristicValue.ToArray()).Replace('-', ' ')}");
            var st = await c.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
            Log($"  subscribe: {st}");
        }
        Log(tx == null ? "Write characteristic missing." : "Ready.");
        return tx != null;
    }

    async Task Send(string hex)
    {
        if (tx == null) { Log("Not connected."); return; }
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        Log($"TX: {hex}");
        var result = await tx.WriteValueWithResultAsync(bytes.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        Log($"Write: {result.Status}");
    }
}
