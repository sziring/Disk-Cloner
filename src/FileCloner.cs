using System;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace DiskCloner
{
    /// <summary>Shared progress/cancel/log state between the worker thread and the window.</summary>
    class Progress
    {
        public long TotalBytes;
        public long DoneBytes;
        public volatile string Phase = "";
        public volatile string Current = "";
        public volatile bool Cancel;
        public long Files, Errors;
        public Action<string> LogSink;

        public void Log(string s)
        {
            Action<string> a = LogSink;
            if (a != null) a(s);
        }
        public void CheckCancel()
        {
            if (Cancel) throw new OperationCanceledException("Cancelled by user.");
        }
    }

    /// <summary>
    /// Copies a whole NTFS directory tree using the Windows backup API, so that security,
    /// alternate streams, junctions/symlinks, sparse files, hard links, short names,
    /// timestamps and attributes are all carried over.
    /// </summary>
    class FileCloner
    {
        const int BUF = 2 * 1024 * 1024;
        readonly Progress p;
        readonly string srcRoot, dstRoot;   // no trailing backslash
        readonly Dictionary<ulong, string> links = new Dictionary<ulong, string>();
        IntPtr buf;
        bool sacl = true;
        bool shortNames = true;
        int shortNameFails;
        int consecutiveErrors;
        int loggedErrors;
        DateTime lastUi = DateTime.MinValue;

        public long Files, Dirs, HardLinks, Errors;

        struct Entry
        {
            public string Name, Alt;
            public uint Attr;
            public long Ct, At, Wt;
        }

        static readonly string[] RootSkip = { "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log.tmp", "DumpStack.log", "$Extend" };

        public FileCloner(string srcRoot, string dstRoot, Progress p)
        {
            this.srcRoot = srcRoot.TrimEnd('\\');
            this.dstRoot = dstRoot.TrimEnd('\\');
            this.p = p;
        }

        public void Run()
        {
            buf = Native.AllocBuffer(BUF);
            try
            {
                Entry root = new Entry();
                CopyDir("", root, false);
            }
            finally { Native.FreeBuffer(buf); buf = IntPtr.Zero; }
        }

        void Error(string path, string what, int code)
        {
            Errors++;
            System.Threading.Interlocked.Increment(ref p.Errors);
            consecutiveErrors++;
            if (loggedErrors < 500)
            {
                loggedErrors++;
                p.Log("  ! " + what + " failed (" + code + ": " + new Win32Exception(code).Message + "): " + path);
                if (loggedErrors == 500) p.Log("  ! (further file errors are counted but not listed)");
            }
            if (code == Native.ERROR_DISK_FULL || code == Native.ERROR_HANDLE_DISK_FULL)
                throw new Exception("The destination partition is full. The clone is incomplete.");
            if (consecutiveErrors > 200)
                throw new Exception("Too many errors in a row - the source snapshot or the destination disk has probably gone away. Last error " + code + ": " + new Win32Exception(code).Message);
        }

        SafeFileHandle OpenSrc(string path, out int err)
        {
            while (true)
            {
                uint access = Native.GENERIC_READ | (sacl ? Native.ACCESS_SYSTEM_SECURITY : 0);
                SafeFileHandle h = Native.CreateFileW(path, access, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
                    Native.FLAG_BACKUP_SEMANTICS | Native.FLAG_OPEN_REPARSE_POINT | Native.FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
                err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (h.IsInvalid && err == Native.ERROR_PRIVILEGE_NOT_HELD && sacl) { sacl = false; continue; }
                return h;
            }
        }

        SafeFileHandle OpenDst(string path, uint disposition, out int err)
        {
            while (true)
            {
                uint access = Native.GENERIC_READ | Native.GENERIC_WRITE | Native.DELETE | Native.WRITE_DAC | Native.WRITE_OWNER | (sacl ? Native.ACCESS_SYSTEM_SECURITY : 0);
                SafeFileHandle h = Native.CreateFileW(path, access, 0, IntPtr.Zero, disposition,
                    Native.FLAG_BACKUP_SEMANTICS | Native.FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
                err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (h.IsInvalid && err == Native.ERROR_PRIVILEGE_NOT_HELD && sacl) { sacl = false; continue; }
                return h;
            }
        }

        /// <summary>Pump every backup stream (data, ADS, security, reparse, EA, sparse) from one handle to the other.</summary>
        bool CopyStreams(SafeFileHandle hs, SafeFileHandle hd, bool count, out int err, out string what)
        {
            IntPtr cr = IntPtr.Zero, cw = IntPtr.Zero;
            err = 0; what = "";
            bool ok = true;
            uint n;
            try
            {
                while (true)
                {
                    p.CheckCancel();
                    uint read;
                    if (!Native.BackupRead(hs, buf, BUF, out read, false, true, ref cr))
                    {
                        err = System.Runtime.InteropServices.Marshal.GetLastWin32Error(); what = "read"; ok = false; break;
                    }
                    if (read == 0) break;
                    uint off = 0;
                    while (off < read)
                    {
                        uint w;
                        if (!Native.BackupWrite(hd, IntPtr.Add(buf, (int)off), read - off, out w, false, true, ref cw) || w == 0)
                        {
                            err = System.Runtime.InteropServices.Marshal.GetLastWin32Error(); what = "write"; ok = false; break;
                        }
                        off += w;
                    }
                    if (!ok) break;
                    if (count) System.Threading.Interlocked.Add(ref p.DoneBytes, read);
                }
            }
            finally
            {
                if (cr != IntPtr.Zero) Native.BackupRead(hs, IntPtr.Zero, 0, out n, true, false, ref cr);
                if (cw != IntPtr.Zero) Native.BackupWrite(hd, IntPtr.Zero, 0, out n, true, false, ref cw);
            }
            return ok;
        }

        void SetShortName(SafeFileHandle hd, string alt)
        {
            if (!shortNames || string.IsNullOrEmpty(alt)) return;
            if (!Native.SetFileShortNameW(hd, alt))
            {
                shortNameFails++;
                if (shortNameFails == 50 && Files + Dirs < 200)
                {
                    shortNames = false; // not supported here (no privilege / disabled on volume) - stop trying
                    p.Log("  note: 8.3 short names could not be set on the destination; continuing without them.");
                }
            }
        }

        static void SetBasic(SafeFileHandle hd, Entry e)
        {
            Native.FILE_BASIC_INFO bi = new Native.FILE_BASIC_INFO();
            bi.CreationTime = e.Ct; bi.LastAccessTime = e.At; bi.LastWriteTime = e.Wt; bi.ChangeTime = 0;
            uint a = e.Attr & (Native.ATTR_READONLY | Native.ATTR_HIDDEN | Native.ATTR_SYSTEM | Native.ATTR_ARCHIVE | Native.ATTR_TEMPORARY | Native.ATTR_NOT_INDEXED);
            bi.FileAttributes = a == 0 ? Native.ATTR_NORMAL : a;
            Native.SetFileInformationByHandle(hd, 0 /*FileBasicInfo*/, ref bi, 40);
        }

        static void SetCompressed(SafeFileHandle hd)
        {
            int ret;
            Native.DeviceIoControl(hd, Native.FSCTL_SET_COMPRESSION, new byte[] { 1, 0 }, 2, null, 0, out ret, IntPtr.Zero);
        }

        List<Entry> Enumerate(string dir, out int err)
        {
            List<Entry> list = new List<Entry>();
            err = 0;
            Native.WIN32_FIND_DATAW fd;
            IntPtr h = Native.FindFirstFileExW(dir + "\\*", 0, out fd, 0, IntPtr.Zero, 2 /*LARGE_FETCH*/);
            if (h == new IntPtr(-1))
            {
                err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (err == 2) err = 0; // empty
                return list;
            }
            try
            {
                do
                {
                    if (fd.cFileName == "." || fd.cFileName == "..") continue;
                    Entry e = new Entry();
                    e.Name = fd.cFileName; e.Alt = fd.cAlternateFileName; e.Attr = fd.dwFileAttributes;
                    e.Ct = ((long)fd.ftCreationHigh << 32) | fd.ftCreationLow;
                    e.At = ((long)fd.ftAccessHigh << 32) | fd.ftAccessLow;
                    e.Wt = ((long)fd.ftWriteHigh << 32) | fd.ftWriteLow;
                    list.Add(e);
                } while (Native.FindNextFileW(h, out fd));
                int e2 = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (e2 != Native.ERROR_NO_MORE_FILES) err = e2;
            }
            finally { Native.FindClose(h); }
            return list;
        }

        void CopyDir(string rel, Entry self, bool skipChildren)
        {
            bool isRoot = rel.Length == 0;
            string s = isRoot ? srcRoot + "\\" : srcRoot + rel;
            string d = isRoot ? dstRoot + "\\" : dstRoot + rel;
            int err; string what;
            p.CheckCancel();

            if (!isRoot && !Native.CreateDirectoryW(d, IntPtr.Zero))
            {
                err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (err != Native.ERROR_ALREADY_EXISTS) { Error(d, "create folder", err); return; }
            }
            Dirs++;
            bool reparse = !isRoot && (self.Attr & Native.ATTR_REPARSE) != 0;

            // folder metadata: security, junction/symlink target, streams
            using (SafeFileHandle hs = OpenSrc(s, out err))
            {
                if (hs.IsInvalid) { Error(s, "open folder", err); }
                else
                {
                    using (SafeFileHandle hd = OpenDst(d, Native.OPEN_EXISTING, out err))
                    {
                        if (hd.IsInvalid) Error(d, "open destination folder", err);
                        else
                        {
                            if (!isRoot) SetShortName(hd, self.Alt);
                            if (!CopyStreams(hs, hd, false, out err, out what)) Error(s, "folder metadata " + what, err);
                            else consecutiveErrors = 0;
                        }
                    }
                }
            }

            if (!reparse && !skipChildren)
            {
                List<Entry> list = Enumerate(isRoot ? srcRoot : s, out err);
                if (err != 0) Error(s, "list folder", err);
                for (int i = 0; i < list.Count; i++)
                {
                    Entry e = list[i];
                    if (isRoot && IsRootSkip(e.Name)) continue;
                    string childRel = rel + "\\" + e.Name;
                    if ((e.Attr & Native.ATTR_DIRECTORY) != 0)
                    {
                        bool skip = isRoot && string.Equals(e.Name, "System Volume Information", StringComparison.OrdinalIgnoreCase);
                        CopyDir(childRel, e, skip);
                    }
                    else CopyFile(childRel, e);
                }
            }

            if (!isRoot)
            {
                using (SafeFileHandle hd = OpenDst(d, Native.OPEN_EXISTING, out err))
                {
                    if (!hd.IsInvalid)
                    {
                        if ((self.Attr & Native.ATTR_COMPRESSED) != 0 && !reparse) SetCompressed(hd);
                        SetBasic(hd, self);
                    }
                }
            }
        }

        static bool IsRootSkip(string name)
        {
            for (int i = 0; i < RootSkip.Length; i++)
                if (string.Equals(name, RootSkip[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        void CopyFile(string rel, Entry e)
        {
            string s = srcRoot + rel, d = dstRoot + rel;
            int err; string what;

            DateTime now = DateTime.UtcNow;
            if ((now - lastUi).TotalMilliseconds > 250) { lastUi = now; p.Current = rel; p.CheckCancel(); }

            if ((e.Attr & Native.ATTR_ENCRYPTED) != 0)
            {
                Error(s, "copy EFS-encrypted file (not supported, copy it manually)", 6002);
                consecutiveErrors = 0;
                return;
            }

            using (SafeFileHandle hs = OpenSrc(s, out err))
            {
                if (hs.IsInvalid) { Error(s, "open", err); return; }

                ulong key = 0; bool multi = false;
                Native.BY_HANDLE_FILE_INFORMATION info;
                if (Native.GetFileInformationByHandle(hs, out info) && info.nNumberOfLinks > 1)
                {
                    multi = true;
                    key = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
                    string existing;
                    if (links.TryGetValue(key, out existing) && Native.CreateHardLinkW(d, existing, IntPtr.Zero))
                    {
                        HardLinks++; Files++; p.Files++; consecutiveErrors = 0;
                        return;
                    }
                }

                using (SafeFileHandle hd = OpenDst(d, Native.CREATE_ALWAYS, out err))
                {
                    if (hd.IsInvalid) { Error(d, "create", err); return; }
                    SetShortName(hd, e.Alt);
                    if ((e.Attr & Native.ATTR_COMPRESSED) != 0 && (e.Attr & Native.ATTR_REPARSE) == 0) SetCompressed(hd);
                    bool ok = CopyStreams(hs, hd, true, out err, out what);
                    SetBasic(hd, e);
                    if (!ok) { Error(s, what, err); return; }
                    if (multi) links[key] = d;
                    Files++; p.Files++; consecutiveErrors = 0;
                }
            }
        }
    }
}
