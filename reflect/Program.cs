using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

var gameDir = Environment.GetEnvironmentVariable("GAME_DIR") ?? throw new Exception("Set GAME_DIR to the game folder");
var dirs = new[] { System.IO.Path.Combine(gameDir, "BepInEx", "interop"), System.IO.Path.Combine(gameDir, "BepInEx", "core") };
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    foreach (var d in dirs) { var p = Path.Combine(d, name.Name + ".dll"); if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p); }
    return null;
};
var asms = new[] { "RebirthCommon.Package", "RebirthClient.Common", "RebirthClient.Scenes", "FMODUnity", "Il2CppSystem.Net.Http", "Il2CppSystem", "Cysharp.Net.Http.YetAnotherHttpHandler" }
    .Select(n => AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(dirs[0], n + ".dll"))).ToArray();
const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
foreach (var full in args)
{
    Type t = null;
    foreach (var a in asms) { try { t = a.GetTypes().FirstOrDefault(x => x.FullName == full); } catch (ReflectionTypeLoadException e) { t = e.Types.FirstOrDefault(x => x?.FullName == full); } if (t != null) break; }
    if (t == null) { Console.WriteLine($"## {full}: NOT FOUND"); continue; }
    Console.WriteLine($"## {t.FullName} : {t.BaseType?.Name} {(t.IsValueType ? "[struct]" : "")}");
    try {
    foreach (var c in t.GetConstructors(all)) Console.WriteLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))}) {(c.IsPublic ? "" : "[nonpublic]")}");
    foreach (var f in t.GetFields(all)) Console.WriteLine($"  field {(f.IsStatic ? "static " : "")}{f.FieldType.Name} {f.Name}");
    foreach (var p in t.GetProperties(all)) Console.WriteLine($"  prop {(p.GetMethod?.IsStatic == true ? "static " : "")}{p.PropertyType.Name} {p.Name} {(p.SetMethod != null ? "{set}" : "")}");
    foreach (var m in t.GetMethods(all).Where(m => !m.IsSpecialName)) Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))}){(m.IsPublic ? "" : " [nonpublic]")}");
    } catch (Exception e) { Console.WriteLine("  err " + e.Message); }
}
