using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Doorstop
{
    // Doorstop 4 entry point. Loaded from doorstop_config.ini via
    //   target_assembly = UnityAgent.dll
    //
    // Two hard rules learned the painful way:
    //
    // 1. This assembly must not reference UnityEngine. Touching a Unity type
    //    before Assembly-CSharp finishes deserialising produces a flood of
    //    "referenced script ... is missing" errors and the game boots broken.
    //
    // 2. Core must not be loaded straight from the AssemblyLoad callback either.
    //    Loading a UnityEngine-referencing assembly while Unity is still mapping
    //    scripts produces the same 424 flood. Wait until the player has finished
    //    starting, then load from a background thread.
    public static class Entrypoint
    {
        public static string Dir;
        static bool loaded;
        const int DelayMs = 4000;

        public static void Log(string m)
        {
            try
            {
                if (Dir == null)
                    Dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "plugins", "UnityAgent");
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, "door.txt"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + m + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }

        public static void Start()
        {
            try { Log("Doorstop Start()"); } catch { }
            AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
        }

        static void OnLoad(object sender, AssemblyLoadEventArgs e)
        {
            string n = null;
            try { n = e.LoadedAssembly.GetName().Name; } catch { return; }
            if (n != "Assembly-CSharp" || loaded) return;
            loaded = true;
            Log("Assembly-CSharp loaded, deferring core load by " + DelayMs + " ms");
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "UnityAgentLoader";
            try { t.Start(); } catch (Exception ex) { Log("thread start failed: " + ex.Message); }
        }

        static void Run()
        {
            try { Thread.Sleep(DelayMs); } catch { }
            LoadCore();
        }

        static void LoadCore()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string dll = Path.Combine(baseDir, "UnityAgent.Core.dll");
                if (!File.Exists(dll)) { Log("core dll missing: " + dll); return; }
                Assembly asm = Assembly.Load(File.ReadAllBytes(dll));
                Log("core dll loaded (bytes)");
                Type t = asm.GetType("UnityAgent");
                if (t == null) { Log("UnityAgent type missing"); return; }
                MethodInfo init = t.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init == null) { Log("Init missing"); return; }
                init.Invoke(null, null);
                Log("Init invoked");
            }
            catch (Exception ex) { Log("load core failed: " + ex); }
        }
    }
}
