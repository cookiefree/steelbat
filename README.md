# SteelBat

A Windows tray icon that shows the battery percentage of your SteelSeries Arctis Nova 5 headset.

![Icon styles](docs/styles.png)

## Install

1. Build `SteelBat.exe` (see below).
2. Run it with the headset's USB dongle plugged in.
3. The icon appears next to the clock (possibly behind the **^** arrow).

While the headset is off, the icon shows its last known level in gray.

Click the icon to check the battery right away. Right-click it for options: icon style, low battery
warning and **Start with Windows**.

It doesn't need SteelSeries GG, and works while GG is open too.

## Supported headsets

- Arctis Nova 5 (tested)
- Arctis Nova 5X (should work, not tested)

Only the wireless dongle is supported, not Bluetooth.

## Build

Uses the C# compiler that comes with Windows, nothing to install:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

## Credits

The battery request comes from [HeadsetControl](https://github.com/Sapd/HeadsetControl).
Not affiliated with SteelSeries.

## License

[MIT](LICENSE)
