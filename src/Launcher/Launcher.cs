// Lanzador de TeknoParrot con los mandos de Wii activados.
//
// Arranca ..\TeknoParrotUi.exe con los mismos argumentos que recibe, añadiendo la variable de entorno
// DOTNET_STARTUP_HOOKS para que .NET cargue TPWiimote.Hook.dll dentro de TeknoParrot. No toca ningún
// fichero de TeknoParrot. Se compila con el csc de .NET Framework (C# 5) para no depender de nada.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

[assembly: AssemblyTitle("TeknoParrot con mandos de Wii")]
[assembly: AssemblyProduct("TPWiimote")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

internal static class Launcher
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string here = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
            string hook = Path.Combine(here, "TPWiimote.Hook.dll");
            string target = Environment.GetEnvironmentVariable("TPWIIMOTE_DESTINO");
            if (string.IsNullOrEmpty(target))
            {
                target = Path.Combine(Path.GetDirectoryName(here) ?? here, "TeknoParrotUi.exe");
                if (!File.Exists(target)) target = Path.Combine(here, "TeknoParrotUi.exe");
            }
            if (!File.Exists(target))
            {
                Error("No encuentro TeknoParrotUi.exe.\n\nEsta carpeta (" + here + ") tiene que estar dentro de la carpeta de TeknoParrot.");
                return 2;
            }
            if (!File.Exists(hook))
            {
                Error("Falta TPWiimote.Hook.dll junto a este programa.");
                return 2;
            }

            var info = new ProcessStartInfo(target);
            info.UseShellExecute = false;
            info.WorkingDirectory = Path.GetDirectoryName(target) ?? here;
            info.Arguments = Join(args);
            string previous = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            info.EnvironmentVariables["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(previous) ? hook : hook + Path.PathSeparator + previous;

            using (var process = Process.Start(info))
            {
                if (process == null) return 1;
                process.WaitForExit();
                return process.ExitCode;
            }
        }
        catch (Exception ex)
        {
            Error("No se pudo abrir TeknoParrot:\n\n" + ex.Message);
            return 1;
        }
    }

    private static void Error(string text)
    {
        MessageBoxW(IntPtr.Zero, text, "TeknoParrot con mandos de Wii", 0x10);
    }

    // Reglas de comillas de CommandLineToArgvW / CRT de Microsoft.
    private static string Join(string[] args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (sb.Length != 0) sb.Append(' ');
            if (arg.Length != 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                sb.Append(arg);
                continue;
            }
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
        return sb.ToString();
    }
}
