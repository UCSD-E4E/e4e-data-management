using System.Reflection;
using System.Runtime.InteropServices;
using E4EDataManagement.Native;
using Xunit;

namespace E4EDataManagement.Tests;

/// <summary>
/// The Rust core speaks UTF-8.  ANSI marshalling uses the Windows code page and breaks any
/// non-ASCII text (e.g. "Caño Amarillo"), so every string crossing the boundary must be UTF-8.
/// </summary>
public class NativeMarshallingTests
{
    private static IEnumerable<MethodInfo> NativeImports() =>
        typeof(DataManager).Assembly
            .GetType("E4EDataManagement.Native.NativeMethods", throwOnError: true)!
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() != null);

    [Fact]
    public void AllStringParameters_AreMarshalledAsUtf8()
    {
        var offenders = NativeImports()
            .SelectMany(m => m.GetParameters().Select(p => (m, p)))
            .Where(x => x.p.ParameterType == typeof(string))
            .Where(x => x.p.GetCustomAttribute<MarshalAsAttribute>()?.Value != UnmanagedType.LPUTF8Str)
            .Select(x => $"{x.m.Name}({x.p.Name})")
            .ToList();

        Assert.True(offenders.Count == 0, "Not UTF-8: " + string.Join(", ", offenders));
    }

    [Fact]
    public void ThereAreNativeImportsToCheck()
    {
        Assert.Contains(NativeImports(), m => m.Name == "e4e_initialize_mission");
    }
}
