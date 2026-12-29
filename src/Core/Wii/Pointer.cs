namespace TPWiimote.Wii;

public struct IrDot
{
    public int X, Y, Size;
    public bool Visible;
}

/// <summary>
/// Zona de la imagen de la cámara del mando (1024x768, ya en espejo y con la barra puesta horizontal)
/// que corresponde a la pantalla. La fija la calibración: con cuatro esquinas es un cuadrilátero; con
/// dos, un rectángulo. Sin calibrar se usa el rectángulo que emplea la Wii para 16:9.
///
/// Con cuatro esquinas se aplica la geometría exacta. El rastreador entrega la posición de la barra en
/// una cámara "nivelada" con el plano que pasa por el mando y la barra; de ahí sale, sin incógnitas, la
/// dirección a la que apunta el mando respecto a la barra, y de esa dirección a la pantalla (un plano,
/// esté donde esté) se va con una homografía que fijan las cuatro esquinas. El único dato supuesto es
/// la focal de la cámara, y un error del 25 % en ella apenas mueve el resultado un 1 %. Un rectángulo
/// de dos esquinas puede fallar más de un 10 % si el jugador no está centrado.
/// </summary>
public sealed class PointerWindow
{
    /// <summary>Focal de la cámara del mando en píxeles (campo de visión de unos 41 x 31 grados).</summary>
    public const double Focal = 1380;

    /// <summary>Esquinas en la cámara: superior izquierda, superior derecha, inferior derecha, inferior izquierda.</summary>
    public readonly float[] X = new float[4], Y = new float[4];
    public readonly bool IsRect;
    private readonly double[] _inverse = new double[9]; // homografía dirección de puntería -> pantalla (0..1)

    public float Left => X[0];
    public float Top => Y[0];
    public float Right => X[2];
    public float Bottom => Y[2];

    public static PointerWindow Rect(float left, float top, float right, float bottom) =>
        new(new[] { left, right, right, left }, new[] { top, top, bottom, bottom }, true);

    public static PointerWindow Quad(float[] x, float[] y) => new(x, y, false);

    public static PointerWindow Default(bool barAbove)
    {
        // 660x370 píxeles de cámara centrados, desplazados según esté la barra encima o debajo de la pantalla
        float centerY = 383.5f + (barAbove ? 85f : -85f);
        return Rect(511.5f - 330f, centerY - 185f, 511.5f + 330f, centerY + 185f);
    }

    private PointerWindow(float[] x, float[] y, bool rect)
    {
        Array.Copy(x, X, 4); Array.Copy(y, Y, 4);
        IsRect = rect;
        if (rect) return;
        // Homografía del cuadrado unidad al cuadrilátero de direcciones (Heckbert) y su inversa por la adjunta.
        var tx = new double[4]; var ty = new double[4];
        for (int i = 0; i < 4; i++) Direction(X[i], Y[i], out tx[i], out ty[i]);
        double x0 = tx[0], x1 = tx[1], x2 = tx[2], x3 = tx[3], y0 = ty[0], y1 = ty[1], y2 = ty[2], y3 = ty[3];
        double sx = x0 - x1 + x2 - x3, sy = y0 - y1 + y2 - y3;
        double dx1 = x1 - x2, dx2 = x3 - x2, dy1 = y1 - y2, dy2 = y3 - y2;
        double det = dx1 * dy2 - dx2 * dy1;
        double g = 0, h = 0;
        if (Math.Abs(det) > 1e-12)
        {
            g = (sx * dy2 - dx2 * sy) / det;
            h = (dx1 * sy - sx * dy1) / det;
        }
        double a = x1 - x0 + g * x1, b = x3 - x0 + h * x3, c = x0;
        double d = y1 - y0 + g * y1, e = y3 - y0 + h * y3, f = y0;
        _inverse[0] = e - f * h; _inverse[1] = c * h - b; _inverse[2] = b * f - c * e;
        _inverse[3] = f * g - d; _inverse[4] = a - c * g; _inverse[5] = c * d - a * f;
        _inverse[6] = d * h - e * g; _inverse[7] = b * g - a * h; _inverse[8] = a * e - b * d;
    }

    /// <summary>
    /// Dirección a la que apunta el mando, como punto del plano tangente centrado en la barra. La barra se
    /// ve en (xn, yn) respecto al eje de la cámara; deshaciendo el giro (primero a los lados, luego arriba
    /// o abajo) el eje de la cámara queda, visto desde la barra, en el punto que se devuelve.
    /// </summary>
    private static void Direction(double camX, double camY, out double tx, out double ty)
    {
        double xn = (511.5 - camX) / Focal, yn = (camY - 383.5) / Focal;
        double k = Math.Sqrt(1 + yn * yn);
        tx = -xn / k;
        ty = -yn * Math.Sqrt(1 + xn * xn + yn * yn) / k;
    }

    /// <summary>Lados de tamaño razonable y forma convexa (las cuatro esquinas, en orden, giran hacia el mismo lado).</summary>
    public bool Valid
    {
        get
        {
            int sign = 0;
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4, k = (i + 2) % 4;
                float ax = X[j] - X[i], ay = Y[j] - Y[i], bx = X[k] - X[j], by = Y[k] - Y[j];
                if (ax * ax + ay * ay < 20 * 20) return false;
                float cross = ax * by - ay * bx;
                if (Math.Abs(cross) < 1) return false;
                int s = cross > 0 ? 1 : -1;
                if (sign == 0) sign = s; else if (s != sign) return false;
            }
            return true;
        }
    }

    /// <summary>De un punto de la cámara a la pantalla: 0..1 dentro, fuera de ese margen si se apunta fuera.</summary>
    public void Map(float camX, float camY, out float x, out float y)
    {
        if (IsRect)
        {
            x = (camX - Left) / (Right - Left);
            y = (camY - Top) / (Bottom - Top);
            return;
        }
        Direction(camX, camY, out var tx, out var ty);
        double w = _inverse[6] * tx + _inverse[7] * ty + _inverse[8];
        // muy lejos del cuadrilátero la proyección se da la vuelta: eso es, sin duda, fuera de la pantalla
        if (Math.Abs(w) < 1e-9 * Math.Abs(_inverse[8]) || (w > 0) != (_inverse[8] > 0)) { x = -10; y = -10; return; }
        x = (float)Math.Clamp((_inverse[0] * tx + _inverse[1] * ty + _inverse[2]) / w, -10, 11);
        y = (float)Math.Clamp((_inverse[3] * tx + _inverse[4] * ty + _inverse[5]) / w, -10, 11);
    }
}

/// <summary>
/// De los puntos infrarrojos de la barra sensora a un punto estable en la imagen de la cámara:
/// elige y sigue la pareja de puntos, corrige el giro del mando y aguanta con un solo punto visible.
/// </summary>
public sealed class PointerTracker
{
    private const float CenterX = 511.5f, CenterY = 383.5f;
    private bool _havePair;
    private float _ax, _ay, _bx, _by; // últimos dos puntos seguidos, en coordenadas de cámara en espejo sin girar
    private float _halfX, _halfY;     // medio vector A->B en el marco ya girado
    private float _roll;              // giro aplicado (radianes)
    private bool _haveRoll;

    public void Reset() { _havePair = false; _haveRoll = false; }

    /// <summary>Devuelve false si no hay ningún punto visible. La salida está en píxeles de cámara.</summary>
    public bool Update(ReadOnlySpan<IrDot> dots, float gx, float gy, float gz, out float camX, out float camY)
    {
        camX = camY = 0;
        Span<float> xs = stackalloc float[4];
        Span<float> ys = stackalloc float[4];
        int count = 0;
        for (int i = 0; i < dots.Length && count < 4; i++)
        {
            if (!dots[i].Visible) continue;
            xs[count] = 1023 - dots[i].X; // la cámara ve la barra en espejo
            ys[count] = dots[i].Y;
            count++;
        }
        if (count == 0) return false;

        // Giro según el acelerómetro: solo fiable con el mando casi quieto y sin apuntar al techo o al suelo.
        float magnitude = MathF.Sqrt(gx * gx + gy * gy + gz * gz);
        bool accelValid = magnitude > 0.7f && magnitude < 1.3f && MathF.Sqrt(gx * gx + gz * gz) > 0.35f;
        float accelRoll = accelValid ? MathF.Atan2(gx, gz) : 0;

        if (count >= 2)
        {
            int ia = 0, ib = 1;
            float best = float.MaxValue;
            if (_havePair)
            {
                // la pareja que menos se ha movido respecto a la anterior
                for (int i = 0; i < count; i++)
                    for (int j = 0; j < count; j++)
                    {
                        if (i == j) continue;
                        float cost = Dist(xs[i], ys[i], _ax, _ay) + Dist(xs[j], ys[j], _bx, _by);
                        if (cost < best) { best = cost; ia = i; ib = j; }
                    }
                if (best > 250 && count > 2) best = float.MaxValue; // salto grande: mejor volver a elegir
            }
            if (best == float.MaxValue)
            {
                // sin referencia: los dos puntos más separados (los extremos de la barra)
                float widest = -1;
                for (int i = 0; i < count; i++)
                    for (int j = i + 1; j < count; j++)
                    {
                        float d = Dist(xs[i], ys[i], xs[j], ys[j]);
                        if (d > widest) { widest = d; ia = i; ib = j; }
                    }
            }
            _ax = xs[ia]; _ay = ys[ia]; _bx = xs[ib]; _by = ys[ib];
            float dx = _bx - _ax, dy = _by - _ay;
            if (dx * dx + dy * dy >= 36)
            {
                // El giro que deja la barra horizontal tiene dos soluciones a 180 grados: se toma la más
                // cercana al acelerómetro, o a la anterior si el mando se está moviendo.
                float line = -MathF.Atan2(dy, dx);
                float reference = accelValid ? accelRoll : _haveRoll ? _roll : 0;
                float roll = Math.Abs(AngleDiff(line, reference)) <= Math.Abs(AngleDiff(line + MathF.PI, reference)) ? line : line + MathF.PI;
                // Los puntos llegan redondeados a píxeles enteros y la barra mide pocos píxeles: el ángulo
                // tiembla hasta medio grado, que lejos del centro de la imagen son varios píxeles. Los cambios
                // pequeños se promedian; un giro de verdad pasa tal cual.
                float change = _haveRoll ? AngleDiff(roll, _roll) : 0;
                if (_haveRoll && Math.Abs(change) < 0.035f) roll = _roll + change * 0.25f;
                _roll = AngleDiff(roll, 0);
                _haveRoll = true;
            }
            else if (!_haveRoll) { _roll = accelRoll; _haveRoll = accelValid; }
            Rotate(_ax, _ay, out var rax, out var ray);
            Rotate(_bx, _by, out var rbx, out var rby);
            _halfX = (rbx - rax) / 2; _halfY = (rby - ray) / 2;
            _havePair = true;
            camX = (rax + rbx) / 2; camY = (ray + rby) / 2;
            return true;
        }

        // Un solo punto: si se venía siguiendo una pareja, se deduce el centro con la separación anterior.
        float x = xs[0], y = ys[0];
        if (_havePair)
        {
            bool isA = Dist(x, y, _ax, _ay) <= Dist(x, y, _bx, _by);
            Rotate(x, y, out var rx, out var ry);
            if (isA) { camX = rx + _halfX; camY = ry + _halfY; }
            else { camX = rx - _halfX; camY = ry - _halfY; }
            // mantener la pareja coherente para el siguiente informe
            Unrotate(camX - _halfX, camY - _halfY, out _ax, out _ay);
            Unrotate(camX + _halfX, camY + _halfY, out _bx, out _by);
            return true;
        }
        if (!_haveRoll && accelValid) { _roll = accelRoll; _haveRoll = true; }
        Rotate(x, y, out camX, out camY);
        return true;
    }

    private void Rotate(float x, float y, out float rx, out float ry)
    {
        float c = MathF.Cos(_roll), s = MathF.Sin(_roll);
        x -= CenterX; y -= CenterY;
        rx = c * x - s * y + CenterX;
        ry = s * x + c * y + CenterY;
    }

    private void Unrotate(float x, float y, out float rx, out float ry)
    {
        float c = MathF.Cos(_roll), s = MathF.Sin(_roll);
        x -= CenterX; y -= CenterY;
        rx = c * x + s * y + CenterX;
        ry = -s * x + c * y + CenterY;
    }

    private static float Dist(float x1, float y1, float x2, float y2)
    {
        float dx = x1 - x2, dy = y1 - y2;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Diferencia a - b llevada a (-pi, pi].</summary>
    private static float AngleDiff(float a, float b)
    {
        float d = (a - b) % (2 * MathF.PI);
        if (d > MathF.PI) d -= 2 * MathF.PI;
        if (d <= -MathF.PI) d += 2 * MathF.PI;
        return d;
    }
}

/// <summary>
/// Suavizado del puntero: quita el temblor de mano y de cámara cuando casi no se mueve, pero deja pasar
/// al instante los movimientos deliberados. Basado en tiempo, no depende de los informes por segundo.
/// </summary>
public sealed class PointerFilter
{
    private bool _valid;
    private float _x, _y;
    public float Strength = 1f; // 0 = sin filtro, 1 = normal, 2 = el doble de suave

    public void Reset() { _valid = false; }

    public void Update(ref float x, ref float y, float elapsedSeconds)
    {
        if (!_valid || Strength <= 0)
        {
            _valid = true; _x = x; _y = y;
            return;
        }
        float distance = MathF.Sqrt((x - _x) * (x - _x) + (y - _y) * (y - _y));
        float response = Math.Clamp(distance / 0.02f, 0f, 1f);
        float tau = 0.025f * Strength * (1f - response);
        float dt = Math.Clamp(elapsedSeconds, 0.001f, 0.1f);
        float alpha = tau > 0.0001f ? 1f - MathF.Exp(-dt / tau) : 1f;
        _x += alpha * (x - _x);
        _y += alpha * (y - _y);
        x = _x; y = _y;
    }
}
