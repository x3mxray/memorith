namespace Memorith.Core;

/// <summary>
/// Anchor type for the domain assembly, used by architecture tests and assembly scanning.
/// </summary>
public static class CoreAssembly
{
    public static System.Reflection.Assembly Assembly => typeof(CoreAssembly).Assembly;
}
