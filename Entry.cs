using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace Doorstop
{
    // Doorstop 4 entry point. Loaded from doorstop_config.ini via
    //   target_assembly = UnityAgent.dll
    // Must NOT reference UnityEngine: doing so before Assembly-CSharp is
    // loaded breaks Unity script deserialization (424 "referenced script is
    // missing"). All Unity work happens in UnityAgent.Core.dll, loaded after
    // Assembly-CSharp appears.
    public static class Entrypoint
    {
        public static string Dir;
        static bool loaded;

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
            try
            {
                Log("Assembly-CSharp loaded");
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string dll = Path.Combine(baseDir, "UnityAgent.Core.dll");
                if (!File.Exists(dll)) { Log("core dll missing: " + dll); return; }
                byte[] data = File.ReadAllBytes(dll);
                Assembly asm = Assembly.Load(data);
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
