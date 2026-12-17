# AGENTS.md — JBL Live 780NC BLE test app (C# WPF, Windows 11 x64)

Minimal test app that controls JBL Live 780NC headphones over BLE using **Protocol 4** (`00 DD`).
All protocol knowledge below was extracted from the decompiled JBL Headphones Android app
(`com.harman.protocol4`, `DeviceInfoFeature5`, `General4Control`, `Live680NCControl`), so the decompile
does not need to be uploaded again.

Files: `Program.cs` (UI + WinRT BLE, connection code), `Protocol4.cs` (pure framing/TLV/parsing, no UI deps).

## Project rules

- Keep the UI minimal (plain buttons, one log box) until hardware testing is finished. No styling or redesign.
- Do NOT touch the connection code (`Connect`, `TryPaired`, `Open`, `Setup`, `Use`, `Step`, `Send`) except for hooks. Every TX and every `RX 0001` packet must stay logged as hex.
- Do NOT modify `.github/workflows` unless instructed.
- Do NOT change dependency versions, target framework or csproj settings unless instructed. The project currently has no NuGet packages.
- Look up the current version before adding any new package; never guess one.
- When a feature is verified on hardware, update the **Status** column below.

## BLE connection (verified, do not reorder)

| Item | Value |
|---|---|
| Service | `65786365-6c70-6f69-6e74-2e636f6d0000` |
| `...0001` | Notify. Protocol 4 responses and notifications. Subscribed. |
| `...0002` | Write. All commands go here with `WriteWithoutResponse`. |
| `...0003` | "Raw" notify. Subscribed and logged if present, purpose unknown. |

Windows steps that work (connects in under 1 s). Headphones must already be paired in Windows Settings:

1. `DeviceInformation.FindAllAsync(GattDeviceService.GetDeviceSelectorFromUuid(Service))`.
2. For each candidate: `GattDeviceService.FromIdAsync(info.Id, GattSharingMode.SharedReadAndWrite)`.
3. `RequestAccessAsync()` and `OpenAsync(SharedReadAndWrite)`. Failures here are logged, not fatal.
4. `service.Session.MaintainConnection = true`.
5. `GetCharacteristicsAsync(Cached)`, then `(Uncached)` if the write characteristic is not found.
6. For `0001` and `0003`: attach `ValueChanged`, then `WriteClientCharacteristicConfigurationDescriptorAsync(Notify)` (failure not fatal).
7. `tx` = characteristic `0002`. Write with `WriteValueWithResultAsync(bytes.AsBuffer(), GattWriteOption.WriteWithoutResponse)`.

Every WinRT call is wrapped in `Step()`: logs `->` / `<-` and gives up after 5 s with a cancel, which is what prevents hangs.
Fallback only if no paired candidate works: 15 s `BluetoothLEAdvertisementWatcher` scan, `FromBluetoothAddressAsync`, `GetGattServicesForUuidAsync(Service, Uncached)`.

After `Ready.` the app sends one status GET in the background (500 ms delay, exceptions swallowed).
`GattSession.MaxPduSize` is logged; multi-frame writes use `MaxPduSize - 15` payload bytes per frame (same as the app).

## Protocol 4 framing

All multi-byte integers are **little-endian**.

```
frame   = 00 DD | cmd(2) | packetCount(1) | packetIndex(1) | payloadSize(2) | payload
TLV     = tag(2) | length(2) | value
```

| Header | Direction | Payload |
|---|---|---|
| `00 DD 01 00` | host -> device GET | list of tag IDs, 2 bytes each, no lengths |
| `00 DD 02 00` | host -> device SET | one or more TLVs. Device acks with a 2-byte status code only (`00 00` = ok) |
| `00 DD 03 00` | device -> host notify (also the reply to GET) | status code(2) + TLVs |

- In a GET reply or notify, the **first packet (index 0)** starts with a 2-byte status code; non-zero means error. Later packets of a multi-packet message have no status code. Reassemble by `packetIndex` until `packetCount` packets are in.
- Single-packet messages have `count=01 index=00`. Long SETs (EQ) are split into chunks of `MaxPduSize - 15` bytes.
- Other command IDs in the source (not used, some dangerous), as bytes on the wire: `FF 00` factory reset (do not send), `01 01` / `02 01` / `03 01` / `04 01` OTA start/data/stop/notify (do not send), `01 02` get analytics, `FF 02` clear analytics, `04 00` notification to device.
- `01 DD` header ("forward") is for the charging case; not used for headphones.

### StatusLevel byte (`StatusLevelSize1Feature`, 1-byte value)

`value = (flag << 7) | (level & 0x7F)`. Level `0x7F` (127) means "ignore / unchanged".
Examples: `FF` = on/ignore, `7F` = off/ignore, `87` = on, level 7, `82` = on, level 2.

## Tag reference

Status: **VERIFIED** = confirmed on the Live 780NC. **UNVERIFIED** = derived from the decompile, not yet tested on hardware.

| Tag | LE bytes | Name | Access | Value | Status |
|---|---|---|---|---|---|
| `0x0049` | `49 00` | AmbientSoundControl | w (also seen in RX) | StatusLevel: `FF` = on, `7F` = off. Always sent together with ANC/AA/TT TLV | VERIFIED |
| `0x0018` | `18 00` | ANC | rw | StatusLevel; level = ANC strength (`FF` = on/ignore, `87` = on level 7) | VERIFIED |
| `0x0019` | `19 00` | Ambient Aware | rw | StatusLevel | VERIFIED |
| `0x001A` | `1A 00` | TalkThru | rw | StatusLevel | VERIFIED |
| `0x000D` | `0D 00` | Battery (left / main) | r | StatusLevel; level (bits 0-6) = percent; flag meaning unknown (charging?) | UNVERIFIED |
| `0x000E` | `0E 00` | Battery (right) | r | same as above; may be absent on headphones | UNVERIFIED |
| `0x0022` | `22 00` | SpatialSoundScene | rw | StatusLevel; flag = on; level **1=Movie, 2=Music, 3=Game** | UNVERIFIED |
| `0x0021` | `21 00` | SpatialSoundMode | rw | StatusLevel; head tracking: 1=fixed, 2=head tracking (not used by buttons) | UNVERIFIED |
| `0x0023` | `23 00` | Sidetone = VoiceAware | rw | StatusLevel; flag = on; level **1=Low, 2=Mid, 3=High** | UNVERIFIED |
| `0x002F` | `2F 00` | HostType | w | 1 byte `01`. The official app sends this first as a handshake | UNVERIFIED |
| `0x0E01` | `01 0E` | EQInfoQuery | rw | **SET** with 1 byte = EQ category; device replies with an `EQInfo` TLV | UNVERIFIED |
| `0x0E02` | `02 0E` | EQInfo | rw | EQ blob, see below | UNVERIFIED |
| `0x0E03` | `03 0E` | EQSequence | rw | list of `[index(1), selected(1), len(2), EQ blob]`. **ID inferred**: constant hidden in decompile, sits between `0x0E02` and `0x0E04` | UNVERIFIED |
| `0x0E04` | `04 0E` | EQCurveSequenceList | rw | Airoha biquad curves, app-generated | not used |
| `0x0E7E` | `7E 0E` | GetDesignEQRawData | r | design EQ raw data | not used |
| `0x0E7F` | `7F 0E` | EQCurve | rw | Airoha biquad curve, app-generated (needed alongside EQInfo on Airoha chips) | not used |
| `0x100F` | `0F 10` | SmartSwitch | rw | 4 x uint16 LE: aac, sbc, latency, latency2 (codec/latency switch; value meanings unknown) | probe only |
| `0x0028` | `28 00` | HiRes | rw | StatusLevel | probe only |
| `0x0029` | `29 00` | SoundEffect | rw | StatusLevel; level 0=Standard 1=TrebleBoost 2=BassBoost 3=Studio 4=Professional. **Not** Smart Audio/Video | not used |
| `0x2D46` | `46 2D` | AudioCodecSetting | rw | StatusLevel | probe only |

Other tags present in the source, not implemented: `0x04` ProductID, `0x05` ColorID, `0x06` DeviceName, `0x0A` MACAddress, `0x0C` FirmwareVersion,
`0x12` AutoPowerOff, `0x15` LRBalance, `0x24` LowEQCompensation, `0x25` MaxVolumeLimit, `0x27` AudioLimiter, `0x2A` AutoPlayPause, `0x2B` SmartTalk, `0x1B` AdaptiveANC.

### Exact packets (generated by `Protocol4.cs`, byte-checked in tests)

| Action | Packet | Status |
|---|---|---|
| ANC On | `00 DD 02 00 01 00 0A 00 49 00 01 00 FF 18 00 01 00 FF` | VERIFIED |
| Ambient Aware | `00 DD 02 00 01 00 0A 00 49 00 01 00 FF 19 00 01 00 FF` | VERIFIED |
| TalkThru | `00 DD 02 00 01 00 0A 00 49 00 01 00 FF 1A 00 01 00 FF` | VERIFIED |
| ANC Off | `00 DD 02 00 01 00 0A 00 49 00 01 00 7F 18 00 01 00 FF` | VERIFIED |
| Status GET (sent on connect) | `00 DD 01 00 01 00 0E 00 0D 00 0E 00 18 00 19 00 1A 00 22 00 23 00` | UNVERIFIED |
| Battery GET | `00 DD 01 00 01 00 04 00 0D 00 0E 00` | UNVERIFIED |
| HostType handshake | `00 DD 02 00 01 00 05 00 2F 00 01 00 01` | UNVERIFIED |
| Spatial Off | `00 DD 02 00 01 00 05 00 22 00 01 00 02` | UNVERIFIED |
| Spatial Movie | `00 DD 02 00 01 00 05 00 22 00 01 00 81` | UNVERIFIED |
| Spatial Music | `00 DD 02 00 01 00 05 00 22 00 01 00 82` | UNVERIFIED |
| Spatial Game | `00 DD 02 00 01 00 05 00 22 00 01 00 83` | UNVERIFIED |
| VoiceAware Off | `00 DD 02 00 01 00 05 00 23 00 01 00 00` | UNVERIFIED |
| VoiceAware Low | `00 DD 02 00 01 00 05 00 23 00 01 00 81` | UNVERIFIED |
| VoiceAware Mid | `00 DD 02 00 01 00 05 00 23 00 01 00 82` | UNVERIFIED |
| VoiceAware High | `00 DD 02 00 01 00 05 00 23 00 01 00 83` | UNVERIFIED |
| EQ query category 0 (Off) | `00 DD 02 00 01 00 05 00 01 0E 01 00 00` | UNVERIFIED |
| EQ query current (255) | `00 DD 02 00 01 00 05 00 01 0E 01 00 FF` | UNVERIFIED |
| EQ sequence GET | `00 DD 01 00 01 00 02 00 03 0E` | UNVERIFIED |
| Smart A/V probe GET | `00 DD 01 00 01 00 08 00 0F 10 28 00 29 00 46 2D` | UNVERIFIED |

Open questions for the Off values: Spatial Off sends `02` (flag 0 + last-used level, as the official app does by default); the alternative is `7F`. VoiceAware Off sends `00` (the app has `OFF = 0`); the alternative is flag 0 + a level.

## EQ

There is **no fixed per-preset packet**. A preset is a full band-data blob; the preset band tables live in the app's own assets/server data, not in the decompile.
The test app therefore asks the device for them and replays what it returns:

- Query categories (`0x0E01` SET): `0` Off, `1` Jazz, `2` Vocal, `3` Bass, `4` Rock, `5` Piano, `6` Club, `7` Studio, `8` Extreme Bass, `255` current EQ.
  Other category IDs are in `P4.CategoryName`.
- Replies arrive as `0x0E02` (or a `0x0E03` list) and are added to the ComboBox. **Apply EQ** sends the selected blob back unchanged:
  `00 DD 02 00 <count> <index> <size> | 02 0E <len(2)> <blob>`, chunked.
- Blob layout (`EQInfoFeature`): `category(1) state(1) bandCount(1) calib(f32) sampleRate(u32) leftGain(f32) rightGain(f32)`,
  then `bandCount x [type(1) freq(f32) gain(f32) q(f32)]` (13 bytes each), then optional UTF-8 name. Floats are little-endian IEEE 754.
  `state`: 1 = save, 0 = apply without saving (as set by the app's `setEQSettings2(eq, save)`).
- Risk: on Airoha-based devices the app also sends an `EQCurve` (`0x0E7F`) generated from the EQ; the app cannot reproduce that. If Apply is acked with status 0 but the sound does not change, this is the likely cause.
- If the device returns a non-zero status code or nothing for categories, the presets are app-side only and must be obtained by other means (e.g. capturing the official app's EQ writes).

## Smart Audio / Video mode — NOT FOUND

The decompile contains no Normal / Audio Mode / Video Mode tag. The only Video Mode references are analytics counters.
Closest candidate is `SmartSwitch` `0x100F` (aac, sbc, latency, latency2 as 4 x uint16), which looks like a codec/latency switch.
Do not guess write values. Use **Probe Smart A/V**: toggle the mode in the official app and diff the `0x100F`, `0x0028`, `0x0029`, `0x2D46` values in the RX log.
Once values are known, add the three buttons and record the bytes here.

## Reading RX in the log

Every packet is logged as `RX 0001: <hex>`. The app then adds decoded lines starting with `   >` (parsed TLVs, SET acks, status codes) or `   !` (problems).
Battery text in the window shows the level of tag `0x0D` (falls back to `0x0E`).
