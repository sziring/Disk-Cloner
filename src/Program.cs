using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace DiskCloner
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
#if TESTBUILD
            // Console test harness (no elevation, never writes to a disk).
            if (args.Length >= 1 && args[0] == "--list")
            {
                List<DiskInfo> disks = Engine.ListDisks();
                foreach (DiskInfo d in disks)
                {
                    Console.WriteLine("Disk {0} {1} {2} {3} sector={4} style={5} boot={6} sys={7} serial={8} err={9}", d.Number, d.Name, Engine.Fmt(d.Size), d.Bus, d.SectorSize, d.Style, d.IsBoot, d.IsSystem, d.Serial, d.Error);
                    foreach (PartInfo p in d.Parts)
                        Console.WriteLine("   #{0} {1} off={2} len={3} letter={4} fs={5} label={6} used={7} vol={8} attr={9:X}", p.Index, p.Kind, p.Offset, p.Length, p.Letter == '\0' ? '-' : p.Letter, p.Fs, p.Label, p.HasUsage ? Engine.Fmt(p.Used) : "?", p.VolName, p.Attr);
                }
                if (args.Length >= 3)
                {
                    int s = int.Parse(args[1]), t = int.Parse(args[2]);
                    ClonePlan plan = Engine.BuildPlan(disks.Find(delegate(DiskInfo x) { return x.Number == s; }), disks.Find(delegate(DiskInfo x) { return x.Number == t; }), args.Length < 4);
                    Console.WriteLine("Plan error: " + plan.Error + "  total=" + Engine.Fmt(plan.TotalBytes));
                    foreach (PlanItem it in plan.Items)
                        Console.WriteLine("   {0} {1} newOff={2} newLen={3} ({4}) end={5}", it.Src.Kind, it.Method, it.NewOffset, it.NewLength, Engine.Fmt(it.NewLength), it.NewOffset + it.NewLength);
                }
                return 0;
            }
            if (args.Length >= 3 && args[0] == "--copytest")
            {
                Progress p = new Progress();
                p.LogSink = Console.WriteLine;
                Native.EnablePrivilege("SeBackupPrivilege"); Native.EnablePrivilege("SeRestorePrivilege"); Native.EnablePrivilege("SeSecurityPrivilege");
                FileCloner fc = new FileCloner(args[1], args[2], p);
                fc.Run();
                Console.WriteLine("files={0} dirs={1} links={2} errors={3} bytes={4}", fc.Files, fc.Dirs, fc.HardLinks, fc.Errors, p.DoneBytes);
                return fc.Errors == 0 ? 0 : 1;
            }
            Console.WriteLine("usage: --list [src dst [noexpand]] | --copytest <srcRoot> <dstRoot>");
            return 2;
#else
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
#endif
        }
    }
}
