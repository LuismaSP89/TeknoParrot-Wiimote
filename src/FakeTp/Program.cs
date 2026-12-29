using System.Diagnostics;
using TPWiimote.Tests;

// Uso: TeknoParrotUi.exe <carpeta real de TeknoParrot> <perfil.xml (copia)> <fichero de salida>
var output = new StringWriter();
int code = 0;
try
{
    output.WriteLine("proceso: " + Process.GetCurrentProcess().ProcessName + ", .NET " + Environment.Version);
    output.WriteLine("DOTNET_STARTUP_HOOKS dentro del proceso: \"" + (Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") ?? "") + "\" (debe estar vacío para que no lo hereden los juegos)");
    output.WriteLine("enganche cargado: " + AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "TPWiimote.Hook"));
    output.WriteLine("carpeta de trabajo: " + Environment.CurrentDirectory);
    Thread.Sleep(1500); // el enganche aún no ve la DLL de TeknoParrot: tiene que esperar sin romper nada
    var harness = new TpHarness(args[0]);
    var profile = harness.LoadProfile(args[1]);
    if (string.IsNullOrEmpty(TpHarness.Get<string>(profile, "ProfileName"))) profile.GetType().GetProperty("ProfileName")!.SetValue(profile, Path.GetFileNameWithoutExtension(args[1]));
    Thread.Sleep(1500);
    harness.StartSession(profile);
    Thread.Sleep(2500);
    harness.EndSession(true);
    Thread.Sleep(1500);
    output.WriteLine("fin normal");
}
catch (Exception e) { output.WriteLine("EXCEPCIÓN: " + e); code = 1; }
File.WriteAllText(args.Length > 2 ? args[2] : "salida.txt", output.ToString());
return code;
