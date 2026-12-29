using System;
using System.IO;
using System.Linq;

/// <summary>
/// Punto de entrada que .NET llama antes del Main de TeknoParrotUi cuando la variable de entorno
/// DOTNET_STARTUP_HOOKS apunta a esta DLL (la pone el lanzador TeknoParrotWiimote.exe).
/// Tiene que llamarse así y no estar en ningún espacio de nombres.
/// </summary>
internal class StartupHook
{
    public static void Initialize()
    {
        try
        {
            var self = typeof(StartupHook).Assembly.Location;
            // Que no lo hereden los procesos que lance TeknoParrot (juegos, actualizador...).
            var hooks = (Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(h => !string.Equals(h.Trim(), self, StringComparison.OrdinalIgnoreCase)).ToArray();
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", hooks.Length == 0 ? null : string.Join(Path.PathSeparator, hooks));

            var process = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
            bool forced = Environment.GetEnvironmentVariable("TPWIIMOTE_FORZAR") == "1";
            if (!forced && !string.Equals(process, "TeknoParrotUi", StringComparison.OrdinalIgnoreCase)) return;
            Launch(Path.GetDirectoryName(self) ?? ".");
        }
        catch
        {
            // Pase lo que pase, TeknoParrot tiene que arrancar igual.
        }
    }

    // Aparte para que Initialize no cargue nada más si no hace falta.
    private static void Launch(string dir)
    {
        TPWiimote.Hook.TpBridge.Start(dir);
    }
}
