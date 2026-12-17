using System.Collections.ObjectModel;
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

    // Protocol 4 additions
    readonly TextBlock battery = new() { Text = "Battery: --", VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 8, 0) };
    readonly ComboBox eqBox = new() { MinWidth = 280, Margin = new(4), DisplayMemberPath = "Display" };
    readonly ObservableCollection<P4.EqEntry> eqItems = new();
    readonly P4.Reassembler rx = new();
    readonly Dictionary<ushort, int> batt = new();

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

        // ---- Protocol 4 additions (derived from the decompiled app, see AGENTS.md) ----
        bar.Children.Add(battery);
        Button("Refresh Status", RequestStatus);
        Button("HostType=1 (handshake)", () => SendFrames(P4.Set(P4.HostType, 0x01)));

        // Spatial Sound (tag 0x22): value = (on << 7) | scene. Movie=1, Music=2, Game=3.
        Button("Spatial Off",   () => SendFrames(P4.Set(P4.SpatialScene, P4.Level(false, 2))));
        Button("Spatial Movie", () => SendFrames(P4.Set(P4.SpatialScene, P4.Level(true, 1))));
        Button("Spatial Music", () => SendFrames(P4.Set(P4.SpatialScene, P4.Level(true, 2))));
        Button("Spatial Game",  () => SendFrames(P4.Set(P4.SpatialScene, P4.Level(true, 3))));

        // VoiceAware / Sidetone (tag 0x23): value = (on << 7) | level. Low=1, Mid=2, High=3.
        Button("VoiceAware Off",  () => SendFrames(P4.Set(P4.Sidetone, P4.Level(false, 0))));
        Button("VoiceAware Low",  () => SendFrames(P4.Set(P4.Sidetone, P4.Level(true, 1))));
        Button("VoiceAware Mid",  () => SendFrames(P4.Set(P4.Sidetone, P4.Level(true, 2))));
        Button("VoiceAware High", () => SendFrames(P4.Set(P4.Sidetone, P4.Level(true, 3))));

        // Smart Audio / Video: no Normal/Audio/Video tag exists in the decompiled source.
        // Read-only probe of the candidate tags; toggle the mode in the phone app and watch the RX lines.
        Button("Probe Smart A/V (read)", () => SendFrames(P4.Get(P4.SmartSwitch, P4.HiRes, P4.SoundEffect, P4.AudioCodec)));

        // EQ: presets are full band-data blobs, not single-byte values. Query them from the device, then replay one.
        Button("Query EQ Presets", QueryEqPresets);
        Button("Read EQ Current", () => SendFrames(P4.Set(P4.EqInfoQuery, 0xFF)));
        Button("Read EQ Sequence", () => SendFrames(P4.Get(P4.EqSequence)));
        eqBox.ItemsSource = eqItems;
        bar.Children.Add(eqBox);
        Button("Apply EQ", ApplyEq);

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
                {
                    var data = e.CharacteristicValue.ToArray();
                    Log($"RX {sender.Uuid.ToString()[^4..]}: {BitConverter.ToString(data).Replace('-', ' ')}");
                    if (sender.Uuid == Notify) OnPacket(data);
                };
                var st = await Step($"WriteClientCharacteristicConfigurationDescriptorAsync({c.Uuid.ToString()[^4..]})",
                    () => c.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify));
                Log($"  subscribe: {st}");
            }
            catch (Exception ex) { Log(ex.Message); } // writes can still be tested without notifications
        }
        tx = characteristics.First(c => c.Uuid == Write);
        Log("Ready.");
        // Ask for battery / ANC / spatial / VoiceAware status. Runs in the background and can never fail the connection.
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            try { await RequestStatus(); } catch (Exception ex) { Log(ex.Message); }
        });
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

    // ---------------- Protocol 4 additions ----------------

    // Sends frames one by one through the existing Send(), so every TX is logged.
    async Task SendFrames(List<byte[]> frames)
    {
        foreach (var f in frames)
        {
            await Send(P4.Hex(f));
            if (frames.Count > 1) await Task.Delay(30);
        }
    }

    async Task RequestStatus()
    {
        if (service != null) Log($"ATT MTU (MaxPduSize): {service.Session.MaxPduSize}");
        await SendFrames(P4.Get(P4.BatteryLeft, P4.BatteryRight, P4.Anc, P4.AmbientAware, P4.TalkThru,
            P4.SpatialScene, P4.Sidetone));
    }

    // Asks the device for its built-in EQ categories one at a time: Off, Jazz, Vocal, Bass, Club, Studio, Extreme Bass.
    async Task QueryEqPresets()
    {
        foreach (byte cat in new byte[] { 0, 1, 2, 3, 6, 7, 8 })
        {
            await SendFrames(P4.Set(P4.EqInfoQuery, cat));
            await Task.Delay(400);
        }
    }

    // Replays the selected EQ blob exactly as the device reported it.
    async Task ApplyEq()
    {
        var item = await Dispatcher.InvokeAsync(() => eqBox.SelectedItem as P4.EqEntry);
        if (item == null) { Log("Pick an EQ entry first (use Query EQ Presets / Read EQ Current / Read EQ Sequence)."); return; }
        int chunk = Math.Max(8, (service?.Session.MaxPduSize ?? 23) - 15);
        Log($"Applying EQ: {item.Display}, {item.Raw.Length} bytes, {chunk} payload bytes per frame");
        await SendFrames(P4.Frames(P4.CmdSet, P4.Tlv(P4.EqInfo, item.Raw), chunk));
    }

    void OnPacket(byte[] data)
    {
        try
        {
            P4.Message? m;
            lock (rx) m = rx.Feed(data);
            if (m == null) return;
            if (m.Note.Length > 0) Log($"   ! {m.Note}");
            if (m.Status < 0) return;
            if (m.Cmd == P4.CmdSet) { Log($"   > SET ack, status 0x{m.Status:X4}{(m.Status == 0 ? " (ok)" : " (error)")}"); return; }
            if (m.Status != 0) { Log($"   ! response status code 0x{m.Status:X4}"); return; }
            foreach (var (tag, value) in m.Tlvs)
            {
                Log($"   > {P4.Describe(tag, value)}");
                OnTlv(tag, value);
            }
        }
        catch (Exception ex) { Log($"parse error: {ex.Message}"); }
    }

    void OnTlv(ushort tag, byte[] v)
    {
        switch (tag)
        {
            case P4.BatteryLeft:
            case P4.BatteryRight:
                if (v.Length != 1) break;
                batt[tag] = v[0] & 0x7F;
                int pct = batt.TryGetValue(P4.BatteryLeft, out var l) ? l : batt[tag];
                Dispatcher.BeginInvoke(() => battery.Text = $"Battery: {pct}%");
                break;
            case P4.EqInfo:
                if (P4.ParseEqInfo(v) is { } one) AddEq(one);
                break;
            case P4.EqSequence:
                foreach (var e in P4.ParseEqSequence(v)) AddEq(e);
                break;
        }
    }

    void AddEq(P4.EqEntry e) => Dispatcher.BeginInvoke(() =>
    {
        int i = eqItems.ToList().FindIndex(x => x.Category == e.Category && x.Index == e.Index);
        if (i >= 0) eqItems[i] = e; else eqItems.Add(e);
        if (eqBox.SelectedIndex < 0) eqBox.SelectedIndex = 0;
    });
}
