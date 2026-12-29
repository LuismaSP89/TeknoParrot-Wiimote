using System.Collections;
using System.Reflection;

namespace TPWiimote.Tests;

/// <summary>
/// Carga la TeknoParrotUi.Common.dll REAL (solo lectura) en este proceso y monta una "sesión de juego"
/// como la que deja TeknoParrot al lanzar un juego, sin abrir TeknoParrot ni ningún juego.
/// </summary>
public sealed class TpHarness
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    public readonly Assembly Common;
    public readonly Type Listener, InputCode, JoystickHelper;
    public object? Current;

    public TpHarness(string tpDir)
    {
        var dirs = new[] { Path.Combine(tpDir, "libs"), tpDir };
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var name = new AssemblyName(e.Name).Name + ".dll";
            foreach (var dir in dirs)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        Common = Assembly.LoadFrom(Path.Combine(tpDir, "libs", "TeknoParrotUi.Common.dll"));
        Listener = Common.GetType("TeknoParrotUi.Common.InputListening.InputListenerRawInput", true)!;
        InputCode = Common.GetType("TeknoParrotUi.Common.InputCode", true)!;
        JoystickHelper = Common.GetType("TeknoParrotUi.Common.JoystickHelper", true)!;
    }

    public object LoadProfile(string xml)
    {
        var method = JoystickHelper.GetMethod("DeSerializeGameProfile", BindingFlags.Public | BindingFlags.Static, new[] { typeof(string), typeof(bool) })!;
        return method.Invoke(null, new object[] { xml, false }) ?? throw new InvalidOperationException("TeknoParrot no pudo leer " + xml);
    }

    public static T? Get<T>(object target, string property) => (T?)target.GetType().GetProperty(property, Any)?.GetValue(target);

    /// <summary>Lo que deja ListenRawInput al arrancar un juego: perfil, oyente vivo y KillMe = false.</summary>
    public object StartSession(object profile)
    {
        var listener = Activator.CreateInstance(Listener)!;
        Listener.GetMethod("InitForTests", Any)!.Invoke(listener, new[] { profile });
        // InitForTests no pone los indicadores por juego que ListenRawInput sí pone al arrancar de verdad
        string emulation = profile.GetType().GetProperty("EmulationProfile", Any)?.GetValue(profile)?.ToString() ?? "";
        foreach (var (field, value) in new[] { ("_isLuigisMansion", "LuigisMansion"), ("_isPrimevalHunt", "PrimevalHunt"), ("_isGunslinger", "GunslingerStratos3") })
            Listener.GetField(field, Any)?.SetValue(listener, emulation == value);
        var handler = Listener.GetField("_encoderHandler", Any)!;
        var encoders = Listener.GetMethod("ProcessRotaryEncoders", Any)!;
        handler.SetValue(null, Delegate.CreateDelegate(handler.FieldType, listener, encoders));
        Listener.GetField("KillMe", Any)!.SetValue(null, false);
        Current = listener;
        return listener;
    }

    /// <summary>Lo que hace TeknoParrot al cerrar el juego. Con <paramref name="clearHandler"/>, además lo de StopListening.</summary>
    public void EndSession(bool clearHandler)
    {
        Listener.GetField("KillMe", Any)!.SetValue(null, true);
        if (clearHandler) Listener.GetField("_encoderHandler", Any)!.SetValue(null, null);
        Current = null;
    }

    public void SetFocus(bool focus) => Listener.GetField("_windowFocus", Any)!.SetValue(Current, focus);

    public byte[] AnalogBytes => (byte[])InputCode.GetField("AnalogBytes")!.GetValue(null)!;

    /// <summary>Todos los botones digitales que TeknoParrot tiene ahora mismo pulsados.</summary>
    public SortedSet<string> Pressed()
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var property in InputCode.GetProperties(BindingFlags.Public | BindingFlags.Static))
            if (property.GetIndexParameters().Length == 0 && IsTrue(property.GetValue(null))) result.Add(property.Name);
        foreach (var field in InputCode.GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var value = field.GetValue(null);
            if (value is byte[] || value == null) continue;
            if (value is IEnumerable list && value is not string)
            {
                int i = 0;
                foreach (var item in list) { Collect(result, field.Name + "[" + i + "]", item); i++; }
            }
            else Collect(result, field.Name, value);
        }
        return result;
    }

    private static void Collect(SortedSet<string> result, string prefix, object? item)
    {
        if (item == null) return;
        foreach (var property in item.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0 || !property.CanRead) continue;
            if (property.PropertyType != typeof(bool) && property.PropertyType != typeof(bool?)) continue;
            if (IsTrue(property.GetValue(item))) result.Add(prefix + "." + property.Name);
        }
        foreach (var field in item.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            if ((field.FieldType == typeof(bool) || field.FieldType == typeof(bool?)) && IsTrue(field.GetValue(item))) result.Add(prefix + "." + field.Name);
    }

    private static bool IsTrue(object? value) => value is true;
}
