using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DiskCloner
{
    enum Method { Skip, Raw, Files }

    class PartInfo
    {
        public int Index;
        public long Offset, Length;
        public Guid Type, Id;
        public ulong Attr;
        public byte[] RawEntry;          // 144-byte PARTITION_INFORMATION_EX
        public int MbrType;
        public char Letter;              // '\0' if none
        public string VolName = "";      // \\?\Volume{guid}\
        public string Fs = "", Label = "";
        public long Total, Free;
        public bool HasUsage;

        public long Used { get { return HasUsage ? Total - Free : Length; } }

        public string Kind
        {
            get
            {
                if (Type == Engine.GptEsp) return "EFI System";
                if (Type == Engine.GptMsr) return "Reserved (MSR)";
                if (Type == Engine.GptRecovery) return "Recovery";
                if (Type == Engine.GptBasic) return "Data";
                if (Type == Guid.Empty) return "MBR type 0x" + MbrType.ToString("X2");
                return "Other";
            }
        }
    }

    class DiskInfo
    {
        public int Number;
        public string Name = "", Serial = "", Bus = "";
        public long Size;
        public int SectorSize = 512;
        public bool IsBoot, IsSystem, IsOffline, IsReadOnly;
        public int Style = 2;            // 0 MBR, 1 GPT, 2 RAW
        public List<PartInfo> Parts = new List<PartInfo>();
        public string Error;
    }

    class PlanItem
    {
        public PartInfo Src;
        public Method Method;
        public long NewOffset, NewLength;
        public Guid NewId;
        public string SnapDevice;
        public string DstVol;            // \\?\Volume{guid}\
        public char NewLetter;
    }

    class ClonePlan
    {
        public DiskInfo Src, Dst;
        public List<PlanItem> Items = new List<PlanItem>();
        public string Error;
        public long TotalBytes;
    }

    static class Engine
    {
        public static readonly Guid GptEsp = new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
        public static readonly Guid GptMsr = new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae");
        public static readonly Guid GptRecovery = new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
        public static readonly Guid GptBasic = new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
        static readonly Guid GptLdmMeta = new Guid("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
        static readonly Guid GptLdmData = new Guid("af9b60a0-1431-4f62-bc68-3311714a69ad");
        static readonly Guid GptSpaces = new Guid("e75caf8f-f680-4cee-afa3-b001e56efc2d");

        const long MB = 1024L * 1024L, GB = 1024L * MB;
        const ulong ATTR_NO_DRIVE_LETTER = 0x8000000000000000UL;
        const int HDR = 48, ENT = 144;

        public static string Fmt(long bytes)
        {
            if (bytes >= 1000 * GB) return (bytes / (double)(1024 * GB)).ToString("0.00") + " TB";
            if (bytes >= GB) return (bytes / (double)GB).ToString("0.0") + " GB";
            return (bytes / (double)MB).ToString("0") + " MB";
        }

        static Exception Win32(string what)
        {
            int e = Marshal.GetLastWin32Error();
            return new Exception(what + " failed (error " + e + ": " + new Win32Exception(e).Message + ")");
        }

        static long AlignUp(long v, long a) { return (v + a - 1) / a * a; }
        static long AlignDown(long v, long a) { return v / a * a; }

        // ------------------------------------------------------------------ disk enumeration

        static SafeFileHandle OpenDisk(int number, uint access)
        {
            SafeFileHandle h = Native.CreateFileW(@"\\.\PhysicalDrive" + number, access, Native.SHARE_READ | Native.SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) throw Win32("Opening disk " + number);
            return h;
        }

        static byte[] GetLayout(SafeFileHandle h)
        {
            byte[] buf = new byte[HDR + ENT * 256];
            int ret;
            if (!Native.DeviceIoControl(h, Native.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, buf, buf.Length, out ret, IntPtr.Zero))
                throw Win32("Reading the partition table");
            return buf;
        }

        static string BusName(int b)
        {
            switch (b)
            {
                case 1: return "SCSI"; case 3: return "ATA"; case 7: return "USB"; case 8: return "RAID";
                case 10: return "SAS"; case 11: return "SATA"; case 12: return "SD"; case 13: return "MMC";
                case 14: return "Virtual"; case 15: return "Virtual"; case 16: return "Storage Spaces"; case 17: return "NVMe";
                default: return "Bus " + b;
            }
        }

        /// <summary>Map "disk:offset" -> volume name (\\?\Volume{guid}\) for all single-extent volumes.</summary>
        static Dictionary<string, string> VolumeMap()
        {
            Dictionary<string, string> map = new Dictionary<string, string>();
            StringBuilder sb = new StringBuilder(300);
            IntPtr f = Native.FindFirstVolumeW(sb, sb.Capacity);
            if (f == new IntPtr(-1)) return map;
            try
            {
                do
                {
                    string vol = sb.ToString();
                    using (SafeFileHandle h = Native.CreateFileW(vol.TrimEnd('\\'), 0, Native.SHARE_READ | Native.SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                    {
                        if (h.IsInvalid) continue;
                        byte[] ext = new byte[8 + 24 * 8];
                        int ret;
                        if (!Native.DeviceIoControl(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, ext, ext.Length, out ret, IntPtr.Zero)) continue;
                        if (BitConverter.ToInt32(ext, 0) != 1) continue;
                        map[BitConverter.ToInt32(ext, 8) + ":" + BitConverter.ToInt64(ext, 16)] = vol;
                    }
                } while (Native.FindNextVolumeW(f, sb, sb.Capacity));
            }
            finally { Native.FindVolumeClose(f); }
            return map;
        }

        static char LetterOf(string vol)
        {
            char[] buf = new char[1024];
            int len;
            if (!Native.GetVolumePathNamesForVolumeNameW(vol, buf, buf.Length, out len)) return '\0';
            string[] names = new string(buf, 0, Math.Min(len, buf.Length)).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string n in names)
                if (n.Length == 3 && n[1] == ':' && n[2] == '\\') return char.ToUpperInvariant(n[0]);
            return '\0';
        }

        public static List<DiskInfo> ListDisks()
        {
            List<DiskInfo> disks = new List<DiskInfo>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_Disk"))
            using (ManagementObjectCollection col = s.Get())
            {
                foreach (ManagementBaseObject mo in col)
                {
                    DiskInfo d = new DiskInfo();
                    d.Number = Convert.ToInt32(mo["Number"]);
                    d.Name = (Convert.ToString(mo["FriendlyName"]) ?? "").Trim();
                    d.Serial = (Convert.ToString(mo["SerialNumber"]) ?? "").Trim();
                    d.Bus = BusName(mo["BusType"] == null ? 0 : Convert.ToInt32(mo["BusType"]));
                    d.Size = mo["Size"] == null ? 0 : (long)Convert.ToUInt64(mo["Size"]);
                    d.IsBoot = mo["IsBoot"] != null && Convert.ToBoolean(mo["IsBoot"]);
                    d.IsSystem = mo["IsSystem"] != null && Convert.ToBoolean(mo["IsSystem"]);
                    d.IsOffline = mo["IsOffline"] != null && Convert.ToBoolean(mo["IsOffline"]);
                    d.IsReadOnly = mo["IsReadOnly"] != null && Convert.ToBoolean(mo["IsReadOnly"]);
                    disks.Add(d);
                }
            }
            disks.Sort(delegate(DiskInfo a, DiskInfo b) { return a.Number.CompareTo(b.Number); });

            Dictionary<string, string> vols = VolumeMap();
            foreach (DiskInfo d in disks)
            {
                try
                {
                    using (SafeFileHandle h = OpenDisk(d.Number, 0))
                    {
                        byte[] geo = new byte[256];
                        int ret;
                        if (Native.DeviceIoControl(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, geo, geo.Length, out ret, IntPtr.Zero))
                        {
                            d.SectorSize = BitConverter.ToInt32(geo, 20);
                            d.Size = BitConverter.ToInt64(geo, 24);
                        }
                        byte[] lay = GetLayout(h);
                        d.Style = BitConverter.ToInt32(lay, 0);
                        int count = BitConverter.ToInt32(lay, 4);
                        for (int i = 0; i < count && d.Style != 2; i++)
                        {
                            int o = HDR + ENT * i;
                            PartInfo p = new PartInfo();
                            p.RawEntry = new byte[ENT];
                            Array.Copy(lay, o, p.RawEntry, 0, ENT);
                            p.Offset = BitConverter.ToInt64(lay, o + 8);
                            p.Length = BitConverter.ToInt64(lay, o + 16);
                            p.Index = BitConverter.ToInt32(lay, o + 24);
                            if (p.Length == 0) continue;
                            if (d.Style == 1)
                            {
                                byte[] g = new byte[16];
                                Array.Copy(lay, o + 32, g, 0, 16); p.Type = new Guid(g);
                                Array.Copy(lay, o + 48, g, 0, 16); p.Id = new Guid(g);
                                p.Attr = BitConverter.ToUInt64(lay, o + 64);
                            }
                            else
                            {
                                p.MbrType = lay[o + 32];
                                if (p.MbrType == 0 || p.MbrType == 0x05 || p.MbrType == 0x0F) continue; // empty / extended container
                            }
                            string vol;
                            if (vols.TryGetValue(d.Number + ":" + p.Offset, out vol))
                            {
                                p.VolName = vol;
                                p.Letter = LetterOf(vol);
                                StringBuilder label = new StringBuilder(300), fs = new StringBuilder(300);
                                uint a, b, c;
                                if (Native.GetVolumeInformationW(vol, label, 300, out a, out b, out c, fs, 300))
                                {
                                    p.Fs = fs.ToString(); p.Label = label.ToString();
                                }
                                ulong fa, tot, fr;
                                if (Native.GetDiskFreeSpaceExW(vol, out fa, out tot, out fr))
                                {
                                    p.Total = (long)tot; p.Free = (long)fr; p.HasUsage = true;
                                }
                            }
                            d.Parts.Add(p);
                        }
                        d.Parts.Sort(delegate(PartInfo a, PartInfo b) { return a.Offset.CompareTo(b.Offset); });
                    }
                }
                catch (Exception ex) { d.Error = ex.Message; }
            }
            return disks;
        }

        // ------------------------------------------------------------------ planning

        public static ClonePlan BuildPlan(DiskInfo src, DiskInfo dst, bool expand)
        {
            ClonePlan plan = new ClonePlan();
            plan.Src = src; plan.Dst = dst;
            if (src == null || dst == null) { plan.Error = "Choose a source disk and a destination disk."; return plan; }
            if (src.Number == dst.Number) { plan.Error = "Source and destination must be different disks."; return plan; }
            if (src.Error != null) { plan.Error = "Cannot read the source disk: " + src.Error; return plan; }
            if (dst.Error != null) { plan.Error = "Cannot read the destination disk: " + dst.Error; return plan; }
            if (dst.IsBoot || dst.IsSystem) { plan.Error = "The destination is the disk Windows is running from. It cannot be erased."; return plan; }
            if (dst.IsReadOnly) { plan.Error = "The destination disk is read-only."; return plan; }
            if (dst.IsOffline) { plan.Error = "The destination disk is offline. Bring it online in Disk Management first."; return plan; }
            if (src.IsOffline) { plan.Error = "The source disk is offline. Bring it online in Disk Management first."; return plan; }
            if (src.Style != 1) { plan.Error = "The source disk is not GPT-partitioned. This tool only clones GPT (UEFI) disks."; return plan; }
            if (src.Parts.Count == 0) { plan.Error = "The source disk has no partitions."; return plan; }
            if (src.SectorSize != dst.SectorSize)
            {
                plan.Error = "The disks use different sector sizes (" + src.SectorSize + " vs " + dst.SectorSize + " bytes); boot partitions cannot be copied between them.";
                return plan;
            }

            long sector = dst.SectorSize;
            long entrySectors = (128 * 128 + sector - 1) / sector;
            long usableEnd = AlignDown(dst.Size - (entrySectors + 2) * sector, MB);
            long fixedCost = 0, sumMin = 0, sumOrig = 0;

            foreach (PartInfo p in src.Parts)
            {
                if (p.Type == GptLdmMeta || p.Type == GptLdmData || p.Type == GptSpaces)
                {
                    plan.Error = "The source is a dynamic disk or Storage Spaces member, which this tool cannot clone.";
                    return plan;
                }
                PlanItem it = new PlanItem();
                it.Src = p;
                it.NewId = Guid.NewGuid();
                if (p.Type == GptMsr) it.Method = Method.Skip;
                else if (p.Letter != '\0' && string.Equals(p.Fs, "NTFS", StringComparison.OrdinalIgnoreCase)) it.Method = Method.Files;
                else it.Method = Method.Raw;

                if (it.Method == Method.Files)
                {
                    long min = AlignUp(p.Used + Math.Max(p.Used / 50, 2 * GB), MB);
                    it.NewLength = min; // provisional
                    sumMin += min;
                    sumOrig += AlignDown(p.Length, MB);
                    plan.TotalBytes += p.Used;
                }
                else
                {
                    it.NewLength = p.Length;
                    fixedCost += AlignUp(p.Length, MB);
                    if (it.Method == Method.Raw) plan.TotalBytes += p.Length;
                }
                plan.Items.Add(it);
            }

            long avail = usableEnd - MB - fixedCost;
            if (sumMin > avail)
            {
                plan.Error = "The destination is too small. The data needs about " + Fmt(sumMin + fixedCost) + " but the destination only has " + Fmt(usableEnd) + ". Free up space on the source and try again.";
                return plan;
            }
            if (sumOrig > 0)
            {
                bool keepOriginal = !expand && sumOrig <= avail;
                long extra = avail - sumMin;
                foreach (PlanItem it in plan.Items)
                {
                    if (it.Method != Method.Files) continue;
                    long orig = AlignDown(it.Src.Length, MB);
                    if (keepOriginal) it.NewLength = orig;
                    else it.NewLength = it.NewLength + AlignDown((long)(extra * ((double)orig / sumOrig)), MB);
                }
            }

            long cur = MB;
            foreach (PlanItem it in plan.Items)
            {
                it.NewOffset = cur;
                cur = AlignUp(cur + it.NewLength, MB);
                if (it.NewOffset + it.NewLength > usableEnd)
                {
                    plan.Error = "The destination is too small: the source partitions need " + Fmt(fixedCost + sumMin) + " but only " + Fmt(usableEnd) + " is available.";
                    return plan;
                }
            }
            return plan;
        }

        // ------------------------------------------------------------------ helpers used while cloning

        static int RunProc(string exe, string args, string stdin, out string output, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.RedirectStandardInput = true;
            using (Process pr = Process.Start(psi))
            {
                StringBuilder sb = new StringBuilder();
                pr.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                pr.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                pr.BeginOutputReadLine(); pr.BeginErrorReadLine();
                try { if (stdin != null) pr.StandardInput.Write(stdin); pr.StandardInput.Close(); } catch { }
                if (!pr.WaitForExit(timeoutMs))
                {
                    try { pr.Kill(); } catch { }
                    output = sb.ToString();
                    return -999;
                }
                pr.WaitForExit();
                lock (sb) output = sb.ToString();
                return pr.ExitCode;
            }
        }

        static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        class Snapshot { public string Id, Device; }

        static Snapshot CreateSnapshot(string volume)
        {
            using (ManagementClass mc = new ManagementClass(new ManagementPath(@"\\.\root\cimv2:Win32_ShadowCopy")))
            {
                ManagementBaseObject inp = mc.GetMethodParameters("Create");
                inp["Volume"] = volume;
                inp["Context"] = "ClientAccessible";
                ManagementBaseObject o = mc.InvokeMethod("Create", inp, null);
                uint rv = Convert.ToUInt32(o["ReturnValue"]);
                if (rv != 0)
                {
                    string why = rv == 6 ? "not enough free space for the snapshot" : rv == 9 ? "another snapshot operation is in progress" :
                        rv == 1 ? "access denied" : rv == 4 ? "volume not supported" : "code " + rv;
                    throw new Exception("Could not create a snapshot of " + volume + " (" + why + ").");
                }
                Snapshot s = new Snapshot();
                s.Id = Convert.ToString(o["ShadowID"]);
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + s.Id + "'"))
                    foreach (ManagementBaseObject mo in q.Get()) s.Device = Convert.ToString(mo["DeviceObject"]);
                if (string.IsNullOrEmpty(s.Device)) throw new Exception("Snapshot of " + volume + " was created but could not be located.");
                return s;
            }
        }

        static void DeleteSnapshot(Snapshot s)
        {
            using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + s.Id + "'"))
                foreach (ManagementObject mo in q.Get()) mo.Delete();
        }

        static void Seek(SafeFileHandle h, long pos)
        {
            long np;
            if (!Native.SetFilePointerEx(h, pos, out np, 0)) throw Win32("Seeking on disk");
        }

        static void RawCopy(SafeFileHandle src, long srcOff, SafeFileHandle dst, long dstOff, long len, IntPtr buf, int bufSize, Progress p)
        {
            long done = 0;
            while (done < len)
            {
                p.CheckCancel();
                uint chunk = (uint)Math.Min(bufSize, len - done), n;
                Seek(src, srcOff + done);
                if (!Native.ReadFile(src, buf, chunk, out n, IntPtr.Zero) || n != chunk) throw Win32("Reading the source disk at offset " + (srcOff + done));
                Seek(dst, dstOff + done);
                if (!Native.WriteFile(dst, buf, chunk, out n, IntPtr.Zero) || n != chunk) throw Win32("Writing the destination disk at offset " + (dstOff + done));
                done += chunk;
                Interlocked.Add(ref p.DoneBytes, chunk);
            }
        }

        static void ZeroRange(SafeFileHandle dst, long off, long len, IntPtr zero, int zeroSize)
        {
            long done = 0;
            while (done < len)
            {
                uint chunk = (uint)Math.Min(zeroSize, len - done), n;
                Seek(dst, off + done);
                if (!Native.WriteFile(dst, zero, chunk, out n, IntPtr.Zero) || n != chunk) throw Win32("Clearing the destination disk at offset " + (off + done));
                done += chunk;
            }
        }

        static string WaitVolume(int disk, long offset, int seconds, Progress p)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                p.CheckCancel();
                string v;
                if (VolumeMap().TryGetValue(disk + ":" + offset, out v)) return v;
                if (DateTime.UtcNow > end) return null;
                Thread.Sleep(1000);
            }
        }

        static string FsOf(string vol)
        {
            StringBuilder label = new StringBuilder(300), fs = new StringBuilder(300);
            uint a, b, c;
            if (Native.GetVolumeInformationW(vol, label, 300, out a, out b, out c, fs, 300)) return fs.ToString();
            return "";
        }

        static void FormatNtfs(string vol, Progress p)
        {
            string name = vol.TrimEnd('\\'), outp;
            int rc = RunProc(Sys("format.com"), "\"" + name + "\" /FS:NTFS /Q /Y /V:CLONE", "\r\n\r\n", out outp, 10 * 60 * 1000);
            for (int i = 0; i < 10; i++)
            {
                if (string.Equals(FsOf(vol), "NTFS", StringComparison.OrdinalIgnoreCase)) return;
                Thread.Sleep(1000);
            }
            p.Log("format.com did not produce an NTFS volume (exit " + rc + "): " + outp.Trim());
            p.Log("Trying the Storage Management formatter instead...");
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_Volume"))
            {
                foreach (ManagementObject mo in s.Get())
                {
                    if (!string.Equals(Convert.ToString(mo["Path"]), vol, StringComparison.OrdinalIgnoreCase)) continue;
                    ManagementBaseObject inp = mo.GetMethodParameters("Format");
                    inp["FileSystem"] = "NTFS"; inp["FileSystemLabel"] = "CLONE"; inp["Full"] = false; inp["Force"] = true;
                    ManagementBaseObject o = mo.InvokeMethod("Format", inp, null);
                    p.Log("Format returned " + Convert.ToString(o["ReturnValue"]));
                }
            }
            for (int i = 0; i < 15; i++)
            {
                if (string.Equals(FsOf(vol), "NTFS", StringComparison.OrdinalIgnoreCase)) return;
                Thread.Sleep(1000);
            }
            throw new Exception("Could not format the new partition " + name + " as NTFS.");
        }

        static char FreeLetter(bool fromEnd, string avoid)
        {
            uint mask = Native.GetLogicalDrives();
            if (fromEnd)
            {
                for (char c = 'Z'; c >= 'D'; c--) if ((mask & (1u << (c - 'A'))) == 0 && avoid.IndexOf(c) < 0) return c;
            }
            else
            {
                for (char c = 'D'; c <= 'Z'; c++) if ((mask & (1u << (c - 'A'))) == 0 && avoid.IndexOf(c) < 0) return c;
            }
            return '\0';
        }

        static byte[] BuildLayout(byte[] header, ClonePlan plan, bool hideFileVolumes)
        {
            int n = plan.Items.Count;
            byte[] buf = new byte[HDR + ENT * n];
            Array.Copy(header, 0, buf, 0, HDR);
            BitConverter.GetBytes(1).CopyTo(buf, 0);          // GPT
            BitConverter.GetBytes(n).CopyTo(buf, 4);
            for (int i = 0; i < n; i++)
            {
                PlanItem it = plan.Items[i];
                int o = HDR + ENT * i;
                Array.Copy(it.Src.RawEntry, 0, buf, o, ENT);  // keeps type GUID and name
                BitConverter.GetBytes(1).CopyTo(buf, o);      // PartitionStyle = GPT
                BitConverter.GetBytes(it.NewOffset).CopyTo(buf, o + 8);
                BitConverter.GetBytes(it.NewLength).CopyTo(buf, o + 16);
                BitConverter.GetBytes(i + 1).CopyTo(buf, o + 24);
                buf[o + 28] = 1;                              // RewritePartition
                buf[o + 29] = 0; buf[o + 30] = 0; buf[o + 31] = 0;
                it.NewId.ToByteArray().CopyTo(buf, o + 48);
                ulong attr = it.Src.Attr;
                if (hideFileVolumes && it.Method == Method.Files) attr |= ATTR_NO_DRIVE_LETTER;
                BitConverter.GetBytes(attr).CopyTo(buf, o + 64);
            }
            return buf;
        }

        static void Ioctl(SafeFileHandle h, uint code, byte[] inBuf, string what)
        {
            int ret;
            if (!Native.DeviceIoControl(h, code, inBuf, inBuf == null ? 0 : inBuf.Length, null, 0, out ret, IntPtr.Zero)) throw Win32(what);
        }

        // ------------------------------------------------------------------ the clone itself

        public static string Run(ClonePlan plan, bool fixBoot, Progress p)
        {
            const int BUF = 4 * 1024 * 1024;
            List<Snapshot> snaps = new List<Snapshot>();
            IntPtr buf = IntPtr.Zero, zero = IntPtr.Zero;
            StringBuilder summary = new StringBuilder();
            Native.SetThreadExecutionState(0x80000001); // keep the PC awake
            try
            {
                buf = Native.AllocBuffer(BUF);
                zero = Native.AllocBuffer((int)MB);
                foreach (string priv in new string[] { "SeBackupPrivilege", "SeRestorePrivilege", "SeSecurityPrivilege", "SeTakeOwnershipPrivilege", "SeManageVolumePrivilege" })
                    if (!Native.EnablePrivilege(priv)) p.Log("Warning: could not enable " + priv);

                // 1. make sure the disks are still the ones the user picked
                p.Phase = "Checking disks";
                List<DiskInfo> now = ListDisks();
                DiskInfo s2 = now.Find(delegate(DiskInfo d) { return d.Number == plan.Src.Number; });
                DiskInfo d2 = now.Find(delegate(DiskInfo d) { return d.Number == plan.Dst.Number; });
                if (s2 == null || s2.Size != plan.Src.Size || s2.Serial != plan.Src.Serial || s2.Parts.Count != plan.Src.Parts.Count)
                    throw new Exception("The source disk changed since it was selected. Press Refresh and try again.");
                if (d2 == null || d2.Size != plan.Dst.Size || d2.Serial != plan.Dst.Serial || d2.IsBoot || d2.IsSystem)
                    throw new Exception("The destination disk changed since it was selected. Press Refresh and try again.");
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory).ToUpperInvariant();
                foreach (PartInfo dp in d2.Parts)
                    if (dp.Letter != '\0' && sysRoot.StartsWith(dp.Letter.ToString()))
                        throw new Exception("The destination disk holds the running Windows installation. Refusing to erase it.");

                using (SafeFileHandle hSrc = OpenDisk(plan.Src.Number, Native.GENERIC_READ))
                {
                    foreach (PlanItem it in plan.Items)
                    {
                        if (it.Method != Method.Raw) continue;
                        uint n;
                        Seek(hSrc, it.Src.Offset);
                        if (!Native.ReadFile(hSrc, buf, 4096, out n, IntPtr.Zero)) throw Win32("Reading the source disk");
                        byte[] bs = new byte[16];
                        Marshal.Copy(buf, bs, 0, 16);
                        if (Encoding.ASCII.GetString(bs, 3, 8) == "-FVE-FS-")
                            throw new Exception("Partition " + it.Src.Index + " on the source is BitLocker-encrypted and locked or not NTFS. Unlock it (or turn BitLocker off) and try again.");
                    }
                }

                // 2. freeze the source volumes with shadow copies (fails early, before anything is erased)
                p.Phase = "Creating snapshots of the source";
                foreach (PlanItem it in plan.Items)
                {
                    if (it.Method != Method.Files) continue;
                    p.Log("Creating a snapshot of " + it.Src.Letter + ": ...");
                    Snapshot s = CreateSnapshot(it.Src.Letter + ":\\");
                    snaps.Add(s);
                    it.SnapDevice = s.Device;
                    p.Log("  snapshot device: " + s.Device);
                }
                p.CheckCancel();

                // 3. wipe the destination
                p.Phase = "Erasing the destination disk";
                p.Log("Erasing disk " + plan.Dst.Number + " (" + plan.Dst.Name + ") ...");
                string script = Path.Combine(Path.GetTempPath(), "diskcloner_" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(script, "select disk " + plan.Dst.Number + "\r\nclean\r\nexit\r\n", Encoding.ASCII);
                string outp;
                int rc = RunProc(Sys("diskpart.exe"), "/s \"" + script + "\"", null, out outp, 5 * 60 * 1000);
                try { File.Delete(script); } catch { }
                if (rc != 0) throw new Exception("diskpart could not erase the destination disk (exit " + rc + "):\r\n" + outp.Trim());
                Thread.Sleep(2000);

                // 4. raw-copy the small boot/recovery partitions, then write the new partition table
                using (SafeFileHandle hSrc = OpenDisk(plan.Src.Number, Native.GENERIC_READ))
                using (SafeFileHandle hDst = OpenDisk(plan.Dst.Number, Native.GENERIC_READ | Native.GENERIC_WRITE))
                {
                    byte[] chk = GetLayout(hDst);
                    if (BitConverter.ToInt32(chk, 0) != 2 && BitConverter.ToInt32(chk, 4) != 0)
                        throw new Exception("The destination disk still has partitions after erasing; stopping to be safe.");

                    foreach (PlanItem it in plan.Items)
                    {
                        if (it.Method == Method.Raw)
                        {
                            p.Phase = "Copying partition " + it.Src.Index + " (" + it.Src.Kind + ")";
                            p.Current = "";
                            p.Log("Copying partition " + it.Src.Index + " (" + it.Src.Kind + ", " + Fmt(it.Src.Length) + ") sector by sector...");
                            RawCopy(hSrc, it.Src.Offset, hDst, it.NewOffset, it.Src.Length, buf, BUF, p);
                        }
                        else if (it.Method == Method.Files)
                        {
                            // remove any stale file system signatures where the new volume will live
                            ZeroRange(hDst, it.NewOffset, Math.Min(4 * MB, it.NewLength), zero, (int)MB);
                            ZeroRange(hDst, it.NewOffset + it.NewLength - MB, MB, zero, (int)MB);
                        }
                    }
                    Native.FlushFileBuffers(hDst);

                    p.Phase = "Writing the partition table";
                    p.Log("Writing the new GPT partition table...");
                    byte[] cd = new byte[24];
                    BitConverter.GetBytes(1).CopyTo(cd, 0);
                    Guid.NewGuid().ToByteArray().CopyTo(cd, 4);
                    BitConverter.GetBytes(128).CopyTo(cd, 20);
                    Ioctl(hDst, Native.IOCTL_DISK_CREATE_DISK, cd, "Initialising the destination disk as GPT");
                    Ioctl(hDst, Native.IOCTL_DISK_UPDATE_PROPERTIES, null, "Refreshing the destination disk");
                    byte[] header = GetLayout(hDst);
                    long usableStart = BitConverter.ToInt64(header, 24), usableLen = BitConverter.ToInt64(header, 32);
                    foreach (PlanItem it in plan.Items)
                        if (it.NewOffset < usableStart || it.NewOffset + it.NewLength > usableStart + usableLen)
                            throw new Exception("Internal error: planned partition does not fit in the usable area of the destination.");
                    Ioctl(hDst, Native.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, BuildLayout(header, plan, true), "Writing the partition table");
                    Ioctl(hDst, Native.IOCTL_DISK_UPDATE_PROPERTIES, null, "Refreshing the destination disk");
                    Native.FlushFileBuffers(hDst);
                }

                // 5. format and file-copy the big NTFS volumes
                foreach (PlanItem it in plan.Items)
                {
                    if (it.Method != Method.Files) continue;
                    p.Phase = "Preparing the new " + it.Src.Letter + ": partition";
                    it.DstVol = WaitVolume(plan.Dst.Number, it.NewOffset, 90, p);
                    if (it.DstVol == null) throw new Exception("Windows did not mount the new partition for " + it.Src.Letter + ": - is automount disabled?");
                    p.Log("Formatting the new " + Fmt(it.NewLength) + " partition for " + it.Src.Letter + ": (" + it.DstVol + ") ...");
                    FormatNtfs(it.DstVol, p);
                    Native.SetVolumeLabelW(it.DstVol, string.IsNullOrEmpty(it.Src.Label) ? null : it.Src.Label);
                    RunProc(Sys("fsutil.exe"), "8dot3name set \"" + it.DstVol.TrimEnd('\\') + "\" 0", null, out outp, 60000);

                    p.Phase = "Copying files from " + it.Src.Letter + ":";
                    p.Log("Copying files from " + it.Src.Letter + ": (" + Fmt(it.Src.Used) + " used) ...");
                    FileCloner fc = new FileCloner(it.SnapDevice, it.DstVol, p);
                    fc.Run();
                    string line = it.Src.Letter + ": " + fc.Files.ToString("N0") + " files, " + fc.Dirs.ToString("N0") + " folders copied (" +
                        fc.HardLinks.ToString("N0") + " hard links), " + fc.Errors.ToString("N0") + " errors";
                    p.Log("  " + line);
                    summary.AppendLine(line);
                }
                p.Current = "";

                // 6. un-hide the cloned volumes and give them drive letters
                p.Phase = "Finishing up";
                try
                {
                    using (SafeFileHandle hDst = OpenDisk(plan.Dst.Number, Native.GENERIC_READ | Native.GENERIC_WRITE))
                    {
                        byte[] header = GetLayout(hDst);
                        Ioctl(hDst, Native.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, BuildLayout(header, plan, false), "Updating partition attributes");
                        Ioctl(hDst, Native.IOCTL_DISK_UPDATE_PROPERTIES, null, "Refreshing the destination disk");
                    }
                }
                catch (Exception ex)
                {
                    p.Log("Warning: could not clear the temporary 'no drive letter' flag: " + ex.Message);
                    summary.AppendLine("WARNING: the cloned data partition is still flagged 'no drive letter'. In diskpart: select disk " + plan.Dst.Number +
                        ", select the partition, then: gpt attributes=0x0000000000000000");
                }
                Thread.Sleep(2000);
                string used = "";
                foreach (PlanItem it in plan.Items)
                {
                    if (it.Method != Method.Files) continue;
                    string v = WaitVolume(plan.Dst.Number, it.NewOffset, 30, p);
                    if (v != null) it.DstVol = v;
                    it.NewLetter = LetterOf(it.DstVol);
                    if (it.NewLetter == '\0')
                    {
                        char c = FreeLetter(false, used);
                        if (c != '\0' && Native.SetVolumeMountPointW(c + ":\\", it.DstVol)) it.NewLetter = c;
                    }
                    if (it.NewLetter != '\0')
                    {
                        used += it.NewLetter;
                        p.Log("The clone of " + it.Src.Letter + ": is now mounted as " + it.NewLetter + ":");
                        summary.AppendLine("Clone of " + it.Src.Letter + ": is mounted as " + it.NewLetter + ":");
                    }
                    else p.Log("Warning: could not assign a drive letter to the clone of " + it.Src.Letter + ":");
                }

                // 7. make the clone bootable
                if (fixBoot)
                {
                    try { FixBoot(plan, p, summary); }
                    catch (Exception ex)
                    {
                        p.Log("Warning: boot configuration step failed: " + ex.Message);
                        summary.AppendLine("WARNING: the boot configuration could not be updated: " + ex.Message);
                    }
                }
                p.Phase = "Done";
                return summary.ToString();
            }
            finally
            {
                foreach (Snapshot s in snaps)
                {
                    try { DeleteSnapshot(s); p.Log("Snapshot removed."); }
                    catch (Exception ex) { p.Log("Warning: could not delete snapshot " + s.Id + ": " + ex.Message); }
                }
                Native.FreeBuffer(buf); Native.FreeBuffer(zero);
                Native.SetThreadExecutionState(0x80000000);
            }
        }

        static bool Exists(string path) { return Native.GetFileAttributesW(path) != 0xFFFFFFFF; }

        static void FixBoot(ClonePlan plan, Progress p, StringBuilder summary)
        {
            PlanItem esp = null, win = null;
            char sysLetter = char.ToUpperInvariant(Environment.SystemDirectory[0]);
            foreach (PlanItem it in plan.Items)
            {
                if (it.Src.Type == GptEsp && it.Method == Method.Raw && esp == null) esp = it;
                if (it.Method == Method.Files && it.NewLetter != '\0' && Exists(it.NewLetter + @":\Windows\System32\config\SYSTEM"))
                    if (win == null || it.Src.Letter == sysLetter) win = it;
            }
            if (win == null) { p.Log("No Windows installation on the clone - boot configuration not needed."); return; }
            if (esp == null) { p.Log("Warning: the source has no EFI System partition; the clone will not be bootable."); return; }

            p.Phase = "Making the clone bootable";
            string espVol = WaitVolume(plan.Dst.Number, esp.NewOffset, 30, p);
            if (espVol == null) throw new Exception("the cloned EFI partition did not mount");
            char e = FreeLetter(true, "");
            if (e == '\0') throw new Exception("no free drive letter");
            if (!Native.SetVolumeMountPointW(e + ":\\", espVol)) throw Win32("Mounting the cloned EFI partition");
            try
            {
                string bcd = e + @":\EFI\Microsoft\Boot\BCD";
                if (!Exists(bcd)) throw new Exception("no BCD store found on the cloned EFI partition");
                string bcdedit = Sys("bcdedit.exe"), store = "/store \"" + bcd + "\" ", o;
                string w = "partition=" + win.NewLetter + ":", s = "partition=" + e + ":";
                int bad = 0;
                if (RunProc(bcdedit, store + "/set {default} device " + w, null, out o, 60000) != 0) { bad++; p.Log("  bcdedit: " + o.Trim()); }
                if (RunProc(bcdedit, store + "/set {default} osdevice " + w, null, out o, 60000) != 0) { bad++; p.Log("  bcdedit: " + o.Trim()); }
                RunProc(bcdedit, store + "/set {bootmgr} device " + s, null, out o, 60000);
                RunProc(bcdedit, store + "/set {memdiag} device " + s, null, out o, 60000);
                // hibernation-resume entries
                if (RunProc(bcdedit, store + "/enum all", null, out o, 60000) == 0)
                {
                    foreach (string block in Regex.Split(o, @"\r?\n\s*\r?\n"))
                    {
                        if (block.IndexOf("winresume", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        Match m = Regex.Match(block, @"\{[0-9a-fA-F]{8}-[0-9a-fA-F\-]{27}\}");
                        if (!m.Success) continue;
                        string dummy;
                        RunProc(bcdedit, store + "/set " + m.Value + " device " + w, null, out dummy, 60000);
                        RunProc(bcdedit, store + "/set " + m.Value + " filedevice " + w, null, out dummy, 60000);
                    }
                }
                if (bad == 0) { p.Log("Boot configuration on the clone now points at the cloned Windows partition."); summary.AppendLine("Boot configuration updated - the clone should be bootable."); }
                else summary.AppendLine("WARNING: bcdedit reported errors; the clone may need a boot repair (see log).");
            }
            finally { Native.DeleteVolumeMountPointW(e + ":\\"); }

            // Make the cloned Windows keep the same drive letters (C: etc.) when it boots.
            string hive = win.NewLetter + @":\Windows\System32\config\SYSTEM", ro;
            if (RunProc(Sys("reg.exe"), "load HKLM\\DCLONE_SYS \"" + hive + "\"", null, out ro, 120000) != 0)
            {
                p.Log("Warning: could not open the cloned registry to fix drive letters: " + ro.Trim());
                return;
            }
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"DCLONE_SYS\MountedDevices", true))
                {
                    if (k != null)
                    {
                        byte[] prefix = Encoding.ASCII.GetBytes("DMIO:ID:");
                        foreach (PlanItem it in plan.Items)
                        {
                            if (it.Src.Letter == '\0') continue;
                            byte[] val = new byte[24];
                            prefix.CopyTo(val, 0);
                            it.NewId.ToByteArray().CopyTo(val, 8);
                            k.SetValue(@"\DosDevices\" + it.Src.Letter + ":", val, RegistryValueKind.Binary);
                        }
                        k.Flush();
                        p.Log("Drive-letter assignments updated inside the cloned Windows.");
                    }
                }
            }
            finally
            {
                GC.Collect(); GC.WaitForPendingFinalizers();
                for (int i = 0; i < 5; i++)
                {
                    if (RunProc(Sys("reg.exe"), "unload HKLM\\DCLONE_SYS", null, out ro, 60000) == 0) break;
                    Thread.Sleep(1000);
                }
            }
        }
    }
}
