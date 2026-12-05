namespace Orbit.Tests;

/// <summary>A tiny assert helper: counts passes and failures, prints each failure.</summary>
public static class Check
{
    public static int Passed, Failed;

    public static void That(bool ok, string what)
    {
        if (ok) Passed++;
        else { Failed++; Console.WriteLine("  FALHOU: " + what); }
    }

    public static void Near(double? actual, double expected, string what, double tol = 0.01) =>
        That(actual is double a && Math.Abs(a - expected) <= tol, $"{what}: esperado {expected}, veio {actual?.ToString() ?? "null"}");

    public static void Eq<T>(T actual, T expected, string what) =>
        That(EqualityComparer<T>.Default.Equals(actual, expected), $"{what}: esperado {expected}, veio {actual}");

    public static void Throws(Action a, string what)
    {
        try { a(); That(false, what + " (não deu erro)"); }
        catch (Exception) { That(true, what); }
    }
}
