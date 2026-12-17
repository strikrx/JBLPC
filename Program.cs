using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Windows.Foundation;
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
                try { await Task.Run(action); } catch (Exception ex) { Log(ex.ToString()); }
                b.IsEnabled = true;
            };
            bar.Children.Add(b);
        }
        Button("Connect", Connect);
        Button("ANC On",        () => Send("00 DD 02 00 01 00 0A 00 49 00 01 00 FF 18 00 01 00 FF"));
        Button("Ambient Aware", () => Send("00 DD 02 00 01 00 0A 00 49 00 01 00 FF 19 00 01 00 FF"));
        Button("TalkThru",      () => Send("00 DD 02 00 01 00 0A 00 49 00 01 00 FF 1A 00 01 00 FF"));
        Button("ANC Off",       () => Send("00 DD 02 00 01 00 0A 00 49 00 01 00 7F 18 00 01 00 FF"));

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

    // Logs before and after a WinRT call, and gives up after 5 seconds.
    async Task<T> Step<T>(string name, Func<IAsyncOperation<T>> start)
    {
        Log($"-> {name}");
        var cts = new CancellationTokenSource();
        var task = Task.Run(() => start().AsTask(cts.Token));
        if (await Task.WhenAny(task, Task.Delay(5000)) != task)
        {
            cts.Cancel();
            // If it finishes late, release what it opened and observe any error.
            _ = task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) (t.Result as IDisposable)?.Dispose();
                else _ = t.Exception;
            });
            throw new TimeoutException($"TIMEOUT after 5 s: {name}");
        }
        var value = await task;
        Log($"<- {name}");
        return value;
    }

    async Task Connect()
    {
        Reset();
        if (await TryPaired()) return;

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
            try
            {
                var d = await Step("FromBluetoothAddressAsync",
                    () => BluetoothLEDevice.FromBluetoothAddressAsync(address, type));
                if (await Open(d)) return;
            }
            catch (Exception ex) { Log(ex.Message); }
        }
        if (await TryPaired()) return;
        Reset();
        Log("Connection failed. See the last '->' or TIMEOUT line above.");
    }

    async Task<bool> TryPaired()
    {
        try
        {
            var known = await Step("FindAllAsync", () => DeviceInformation.FindAllAsync(
                GattDeviceService.GetDeviceSelectorFromUuid(Service)));
            Log($"{known.Count} paired candidate(s)");
            foreach (var info in known)
            {
                Log($"Paired candidate: {info.Name}");
                try
                {
                    Reset();
                    service = await Step("GattDeviceService.FromIdAsync", () =>
                        GattDeviceService.FromIdAsync(info.Id, GattSharingMode.SharedReadAndWrite));
                    if (service != null && await Setup()) return true;
                }
                catch (Exception ex) { Log(ex.Message); }
            }
        }
        catch (Exception ex) { Log(ex.Message); }
        return false;
    }

    async Task<bool> Open(BluetoothLEDevice? d)
    {
        if (d == null) return false;
        Reset();
        device = d;
        var result = await Step("GetGattServicesForUuidAsync",
            () => d.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached));
        Log($"Service lookup {result.Status}, {result.Services.Count} match(es)");
        service = result.Services.FirstOrDefault();
        return service != null && await Setup();
    }

    async Task<bool> Setup()
    {
        var s = service!;
        // Access and open results are informative; a failure here must not stop discovery.
        try { Log($"Service access: {await Step("RequestAccessAsync", () => s.RequestAccessAsync())}"); }
        catch (Exception ex) { Log(ex.Message); }
        try { Log($"Service open: {await Step("OpenAsync", () => s.OpenAsync(GattSharingMode.SharedReadAndWrite))}"); }
        catch (Exception ex) { Log(ex.Message); }
        try
        {
            s.Session.MaintainConnection = true; // ask Windows to bring up and hold the BLE link
            Log($"Session: {s.Session.SessionStatus}");
        }
        catch (Exception ex) { Log(ex.Message); }

        foreach (var mode in new[] { BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached })
        {
            try
            {
                var chars = await Step($"GetCharacteristicsAsync({mode})", () => s.GetCharacteristicsAsync(mode));
                Log($"Characteristics {chars.Status}, count {chars.Characteristics.Count}");
                if (chars.Status == GattCommunicationStatus.Success &&
                    chars.Characteristics.Any(c => c.Uuid == Write))
                {
                    await Use(chars.Characteristics);
                    return true;
                }
            }
            catch (Exception ex) { Log(ex.Message); }
        }
        return false;
    }

    async Task Use(IReadOnlyList<GattCharacteristic> characteristics)
    {
        foreach (var c in characteristics)
        {
            Log($"  {c.Uuid} [{c.CharacteristicProperties}]");
            if (c.Uuid != Notify && c.Uuid != Raw) continue;
            try
            {
                c.ValueChanged += (sender, e) =>
                    Log($"RX {sender.Uuid.ToString()[^4..]}: {BitConverter.ToString(e.CharacteristicValue.ToArray()).Replace('-', ' ')}");
                var st = await Step($"WriteClientCharacteristicConfigurationDescriptorAsync({c.Uuid.ToString()[^4..]})",
                    () => c.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify));
                Log($"  subscribe: {st}");
            }
            catch (Exception ex) { Log(ex.Message); } // writes can still be tested without notifications
        }
        tx = characteristics.First(c => c.Uuid == Write);
        Log("Ready.");
    }

    async Task Send(string hex)
    {
        var target = tx;
        if (target == null) { Log("Not connected."); return; }
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        Log($"TX: {hex}");
        var result = await Step("WriteValueWithResultAsync",
            () => target.WriteValueWithResultAsync(bytes.AsBuffer(), GattWriteOption.WriteWithoutResponse));
        Log($"Write: {result.Status}");
    }
}
