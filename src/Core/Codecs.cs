using Microsoft.Win32;

namespace TPWiimote;

/// <summary>
/// Juegos cuyas películas están en Indeo 5 (Haunted Museum II: "MOVIE READ_ERROR" y cierre al empezar la
/// demo). Windows ya no trae ese códec. El juego lleva el suyo (ir50_32.dll, junto al ejecutable) e
/// intenta apuntarlo con regsvr32 en cada arranque, pero eso escribe para todo el equipo y solo sale si
/// TeknoParrot se abre como administrador. Aquí se apunta para el usuario, que no necesita permisos:
/// Windows mira primero en HKCU\...\Drivers32. El valor es solo el nombre del fichero, sin ruta: Windows
/// lo busca en la carpeta del programa que abre el vídeo, así que el juego se puede mover y solo lo usan
/// los programas que traen esa DLL en su carpeta. No toca nada del juego ni de TeknoParrot.
/// </summary>
public static class VideoCodecs
{
    public const string DriversPath = @"Software\Microsoft\Windows NT\CurrentVersion\Drivers32";
    public const string File50 = "ir50_32.dll", Value50 = "vidc.iv50";

    /// <summary>Clave de HKCU donde se apunta. Las pruebas ponen otra para no tocar la de Windows.</summary>
    public static string Key = DriversPath;

    /// <summary>
    /// Si el juego trae el códec y Windows no lo tiene apuntado, lo apunta para este usuario.
    /// Devuelve la línea para el registro, o null si no había nada que hacer.
    /// </summary>
    public static string? Ensure(string? gameExe)
    {
        try
        {
            var folder = string.IsNullOrWhiteSpace(gameExe) ? null : Path.GetDirectoryName(gameExe);
            if (string.IsNullOrEmpty(folder) || !File.Exists(Path.Combine(folder, File50))) return null;
            if (Key == DriversPath)
            {
                // Los juegos son de 32 bits: si ya está apuntado para todo el equipo, no hace falta nada.
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                using var all = machine.OpenSubKey(DriversPath);
                if (all?.GetValue(Value50) is string system && system.Trim().Length != 0) return null;
            }
            using var key = Registry.CurrentUser.CreateSubKey(Key, true);
            if (key == null || (key.GetValue(Value50) is string mine && mine.Trim().Length != 0)) return null;
            key.SetValue(Value50, File50, RegistryValueKind.String);
            return "Vídeo: el juego trae su códec Indeo 5 (" + File50 + ") y Windows no lo tenía apuntado; queda apuntado para este usuario";
        }
        catch (Exception ex) { return "Vídeo: no se pudo apuntar el códec Indeo 5 del juego: " + ex.Message; }
    }
}
