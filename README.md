# DiskCloner

A small, free Windows tool that clones one disk to another while Windows is running — including to a **smaller** disk, as long as the data fits. It is a single `.exe` with no installer and no dependencies beyond what ships with Windows. I.E. clone and replace my existing C: drive to a new larger drive or vice versa.

> **Use at your own risk.** This program erases the destination disk and writes partition tables and boot configuration. It comes with **no warranty, no guarantee and no support**, and the authors accept **no responsibility** if it does not work as expected, damages your computer, or loses your data. **Always back up anything you care about before using it.** See [Disclaimer](#disclaimer).

## What it does

- Lists the disks in the PC and lets you pick a **source** and a **destination**.
- Clones the source to the destination while Windows keeps running, using a Volume Shadow Copy snapshot.
- Shrinks or grows the main partition to fit the destination (for example a 4 TB drive with 600 GB used onto a 1 TB drive).
- Updates the boot configuration on the clone so it can boot, and keeps the same drive letters (`C:` stays `C:`).
- Copies directly from source to destination. No temporary image file is written anywhere.

## How it works

1. Takes a snapshot of each lettered NTFS volume on the source. If this fails, it stops before anything is erased.
2. Erases the destination disk (`diskpart clean`).
3. Copies small partitions without a drive letter (EFI System, Recovery, and similar) sector by sector.
4. Writes a new GPT partition table on the destination, with new disk and partition IDs.
5. Formats the new data partition(s) as NTFS and copies every file from the snapshot using the Windows backup API. Permissions, owners, alternate data streams, hard links, junctions and symbolic links, sparse and compressed files, 8.3 short names, timestamps and attributes are carried over.
6. Edits the boot configuration (BCD) and the drive-letter table inside the clone so it points at the new disk. The running PC's own boot settings are not touched.
7. Removes the snapshot.

## Requirements

| | |
|---|---|
| Operating system | Windows 10 or Windows 11, 64-bit (x64) |
| Runtime | .NET Framework 4.x — already included in Windows 10 and 11 |
| Rights | Administrator (the program asks through the normal UAC prompt) |
| Source disk | GPT-partitioned basic disk (the normal layout for UEFI PCs) |
| Destination disk | Any disk other than the one Windows is running from, large enough for the data in use, with the same logical sector size as the source |

**Tested on:** one Windows 11 Pro x64 PC, cloning a 4 TB internal NVMe SSD to a smaller 1 TB external USB SSD. The PC was then started from the clone and ran normally.
**Expected to work, but not tested:** Windows 10 x64, Windows Server 2016 and later.
**Not supported:** Windows 8.1 and earlier, 32-bit Windows.

## How to use it

1. Close other programs. Files saved after the clone starts are not included.
2. Run `DiskCloner.exe` and accept the administrator prompt.
3. Choose the **source** disk (copy from) and the **destination** disk (copy to). The disk Windows is running from is never offered as a destination.
4. Check the planned layout shown for the destination.
5. Click **Start clone**, read the confirmation, and type `ERASE` to continue.
6. Wait. Do not unplug either disk. The PC is kept awake while the clone runs.

To start the PC from the clone, choose it in the firmware boot menu, or install it in place of the original drive.

A log is written to `DiskCloner.log` next to the program.

## Limitations and things to know

- **The destination is completely erased.** Check the disk you picked before typing `ERASE`.
- Only **GPT** source disks are supported. MBR disks, dynamic disks and Storage Spaces members are refused.
- The clone is **not BitLocker-encrypted**, even if the source is. Turn BitLocker back on after booting from the clone if you use it. A locked BitLocker volume cannot be cloned.
- **EFS-encrypted files are not copied.** They are listed as errors in the log.
- `pagefile.sys`, `hiberfil.sys`, `swapfile.sys` and the contents of `System Volume Information` (including System Restore points) are skipped. Windows recreates them.
- The snapshot is **crash-consistent**: the clone looks like the source did at a sudden power-off at the moment the clone started. Windows recovers from this normally, but close databases and other programs first.
- The snapshot needs some free space on each source volume. If a volume is almost full, the snapshot cannot be created and the clone stops before erasing anything.
- Only NTFS volumes **with a drive letter** are copied file by file and can be resized. Every other partition is copied sector by sector at its original size.
- Files stored with Windows "Compact OS" compression may be stored uncompressed on the clone and take more space.
- Per-folder case-sensitivity settings are not carried over.
- The Windows Recovery Environment on the clone may need re-registering after first boot: run `reagentc /disable` and then `reagentc /enable` from an administrator prompt.
- If you cancel or the clone fails partway, the destination is left incomplete and must be cloned again.
- File IDs and the NTFS volume serial number are different on the clone. A small number of programs tie their licence to these and may ask to be reactivated.

## Building from source

No Visual Studio or SDK is needed. The C# compiler that ships with Windows is enough.

- **Compiler:** `csc.exe` from .NET Framework 4.x, found at `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
- **Language level:** C# 5
- **References:** `System.dll`, `System.Core.dll`, `System.Management.dll`, `System.Windows.Forms.dll`, `System.Drawing.dll` (all part of .NET Framework)

Run:

```
build.cmd
```

This produces `DiskCloner.exe` in the same folder. `build.cmd test` also builds `DiskClonerTest.exe`, a console harness that does not need administrator rights and never writes to a disk:

```
DiskClonerTest.exe --list                    list disks and partitions
DiskClonerTest.exe --list 0 1                also show the plan for cloning disk 0 to disk 1
DiskClonerTest.exe --copytest <src> <dst>    run the file-copy engine between two folders
```

### Source files

| File | Purpose |
|---|---|
| `src/Program.cs` | Entry point, and the console test harness |
| `src/MainForm.cs` | The window, confirmation dialog and progress display |
| `src/Engine.cs` | Disk listing, clone planning, snapshot, sector copy, partition table, boot fix |
| `src/FileCloner.cs` | File-level copy using the Windows backup API |
| `src/Native.cs` | Windows API declarations |
| `src/app.manifest` | Requests administrator rights |
| `build.cmd` | Build script |

## Origin

DiskCloner was originally created with **Claude Fable 5.2**, an AI model made by Anthropic, using Claude Code. The code was generated by the model and has had only limited real-world testing. Review it yourself before trusting it with anything important.

### Credits

- **Claude Fable 5.2** (Anthropic) — design and all source code.
- **Steve Ziring** — prompt engineer. Directed the project and tested it; did not write or edit the code directly.

## License

Released under the [MIT License](LICENSE). You may use, copy, modify, share and sell it freely, with or without changes. The only condition is that the license text and copyright notice stay with copies of the software.

## Disclaimer

This software is provided "as is", without warranty of any kind, express or implied. There is no guarantee that it will work as expected, on your hardware or at all. It performs destructive operations on disks: it can erase data, leave a disk unusable, or leave a PC unable to boot. The authors and contributors accept no responsibility or liability for any damage, data loss or other harm arising from its use.

**Always keep a separate backup of your data before cloning.** Free is free.
