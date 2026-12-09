// Finishes the single-DLL build of VS Director Fork after ILRepack has merged VSImGui and the
// ImGui.NET bindings into VSDirectorFork.dll:
//   1. VSImGui.NativesLoader.Load now calls VSDirector.Runtime.EmbeddedImGuiNatives.Load, which
//      unpacks the native libraries from this assembly instead of the mod's native/ folder.
//   2. The cimgui native libraries are added as deflate-compressed resources.
//   3. The ImGui layout file is renamed so a standalone VSImGui in the same game keeps its own.
// usage: ImGuiMerge <merged dll> <vsimgui native dir> [reference dir...]
using System.IO.Compression;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: ImGuiMerge <merged dll> <vsimgui native dir> [reference dir...]");
    return 2;
}

string dllPath = Path.GetFullPath(args[0]);
string nativeDir = Path.GetFullPath(args[1]);
const string ResourcePrefix = "vsdirectorfork.natives/";
string[] platforms = ["win", "linux", "mac", "macarm"];
string[] forbiddenReferences = ["VSImGui", "VSImGui_DebugTools", "ImGui.NET", "ImGuizmo.NET", "ImNodes.NET", "ImPlot.NET", "ImGuiController_OpenTK"];

using var resolver = new DefaultAssemblyResolver();
foreach (string dir in args.Skip(2)) resolver.AddSearchDirectory(Path.GetFullPath(dir));
using var module = ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(dllPath)), new ReaderParameters { AssemblyResolver = resolver });

// 1. Redirect the native loader.
TypeDefinition loader = module.GetType("VSImGui.NativesLoader") ?? throw Fail("VSImGui.NativesLoader not found; was VSImGui merged?");
MethodDefinition load = loader.Methods.Single(m => m.Name == "Load" && m.Parameters.Count == 2);
TypeDefinition embedded = module.GetType("VSDirector.Runtime.EmbeddedImGuiNatives") ?? throw Fail("EmbeddedImGuiNatives not found");
MethodDefinition target = embedded.Methods.Single(m => m.Name == "Load" && m.Parameters.Count == 2);
for (int i = 0; i < 2; i++)
{
    if (load.Parameters[i].ParameterType.FullName != target.Parameters[i].ParameterType.FullName)
        throw Fail($"parameter {i} mismatch: {load.Parameters[i].ParameterType} vs {target.Parameters[i].ParameterType}");
}
load.Body = new MethodBody(load);
ILProcessor il = load.Body.GetILProcessor();
il.Emit(OpCodes.Ldarg_0);
il.Emit(OpCodes.Ldarg_1);
il.Emit(OpCodes.Call, target);
il.Emit(OpCodes.Ret);

// 2. Separate layout file (VSImGui writes ModConfig/imgui.ini).
int renamed = 0;
foreach (MethodDefinition method in module.GetType("VSImGui.Controller")?.Methods ?? throw Fail("VSImGui.Controller not found"))
{
    if (!method.HasBody) continue;
    foreach (Instruction instruction in method.Body.Instructions)
    {
        if (instruction.OpCode == OpCodes.Ldstr && (string)instruction.Operand == "imgui.ini")
        {
            instruction.Operand = "vsdirectorfork-imgui.ini";
            renamed++;
        }
    }
}
if (renamed != 1) throw Fail($"expected one \"imgui.ini\" literal in VSImGui.Controller, found {renamed}");

// 3. Native libraries.
long raw = 0, packed = 0;
foreach (string platform in platforms)
{
    string dir = Path.Combine(nativeDir, platform);
    string[] files = Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    // VSImGui 1.1 (game 1.21) ships no Apple Silicon build.
    if (files.Length == 0 && platform == "macarm") { Console.WriteLine("ImGuiMerge: no macarm natives, skipped"); continue; }
    if (files.Length != 4) throw Fail($"expected 4 native libraries in {dir}, found {files.Length}");
    foreach (string file in files.OrderBy(f => f, StringComparer.Ordinal))
    {
        byte[] bytes = File.ReadAllBytes(file);
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(bytes);
        string name = $"{ResourcePrefix}{platform}/{Path.GetFileName(file)}";
        module.Resources.Add(new EmbeddedResource(name, ManifestResourceAttributes.Private, output.ToArray()));
        raw += bytes.Length;
        packed += output.Length;
    }
}

List<string> leftovers = module.AssemblyReferences.Where(r => forbiddenReferences.Contains(r.Name)).Select(r => r.Name).ToList();
if (leftovers.Count > 0) throw Fail("merged assembly still references " + string.Join(", ", leftovers));

string temporary = dllPath + ".tmp";
module.Write(temporary);
File.Move(temporary, dllPath, overwrite: true);
Console.WriteLine($"ImGuiMerge: patched NativesLoader, layout file, embedded natives {raw / 1024} KiB -> {packed / 1024} KiB");
return 0;

static Exception Fail(string message)
{
    Console.Error.WriteLine("ImGuiMerge: " + message);
    return new InvalidOperationException(message);
}
