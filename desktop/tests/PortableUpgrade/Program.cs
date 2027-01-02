using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

// 仅由 verify_release.py 在刚通过验包、自测和隔离采样的目录内调用。
// 旧包只解压，不运行。用递增版本的候选执行更新及 --diagnose。
if (args is not [var runtime, var package, var previous] || !File.Exists("probe/probe.json"))
    throw new ArgumentException("请通过 verify_release.py --upgrade-check 调用。");
var workspace = Path.GetFullPath("upgrade-" + Guid.NewGuid().ToString("N"));
var root = Path.Combine(workspace, "Zhulong");
var data = Path.Combine(root, "data");
var updates = Path.Combine(root, "updates");
const string manifest = "runtime-manifest.json";
using var candidate = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(runtime, manifest)));
var version = candidate.RootElement.GetProperty("version").GetString()!;
var expected = Digest(Path.Combine(runtime, manifest));

// 调用实际更新器的私有步骤。接口若变化就让验收失败，不在发行程序增加测试入口。
var app = Assembly.LoadFrom(Path.Combine(runtime, "Zhulong.dll"));
var updater = app.GetType("Zhulong.Desktop.UpdateApply", true)!;
object? Call(string name, params object[] values)
{
    var method = updater.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(m => m.Name == name && m.GetParameters()[0].ParameterType == typeof(string));
    try { return method.Invoke(null, values); }
    catch (TargetInvocationException error) { throw error.InnerException!; }
}

ZipFile.ExtractToDirectory(previous, workspace);
var prior = Call("ReadManifest", root)!;
var pkg = Activator.CreateInstance(app.GetType("Zhulong.Desktop.UpdatePackage", true)!,
    [version, Path.GetFileName(package), new FileInfo(package).Length, Digest(package), "v" + version])!;
var plan = Activator.CreateInstance(updater.GetNestedType("Plan", BindingFlags.NonPublic)!, [pkg, data, 0, 0L, false])!;
Call("CheckUpdate", root, data, pkg, prior, false);
Call("ValidateFiles", root, data, prior);
using var old = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, manifest)));
var owned = old.RootElement.GetProperty("files").EnumerateObject().Select(x => x.Name).Append(manifest).ToArray();
if (Directory.GetFiles(workspace, "*", SearchOption.AllDirectories).Length != owned.Length)
    throw new InvalidDataException("旧包混入非清单文件。");

Directory.CreateDirectory(data);
Directory.CreateDirectory(updates);
foreach (var file in Directory.GetFiles("probe"))
    File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
File.WriteAllText(Path.Combine(updates, "kept.txt"), "keep", System.Text.Encoding.UTF8);
File.WriteAllText(Path.Combine(root, "private.txt"), "keep", System.Text.Encoding.UTF8);
var keep = Directory.GetFiles(data).Select(path => Path.GetRelativePath(root, path))
    .Append("updates/kept.txt").Append("private.txt").ToArray();
Dictionary<string, string> Snapshot(IEnumerable<string> names) =>
    names.ToDictionary(name => name, name => Digest(Path.Combine(root, name)));
var baseline = Snapshot(owned);
var saved = Snapshot(keep);
var candidateFiles = candidate.RootElement.GetProperty("files").EnumerateObject().Select(x => x.Name).ToArray();
foreach (var fail in new[] { true, false })
{
    var backup = Path.Combine(updates, "rollback-" + Guid.NewGuid().ToString("N"));
    foreach (var name in owned)
    {
        var dest = Path.Combine(backup, name);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(Path.Combine(root, name), dest);
    }
    using var stream = File.OpenRead(package);
    var verified = false;
    var injected = new IOException("演练启动失败");
    Action check = () =>
    {
        if (Digest(Path.Combine(root, manifest)) != expected) throw new IOException("新清单不匹配。");
        Call("ValidateFiles", root, data, Call("ReadManifest", root)!);
        verified = true;
        if (fail) throw injected;
        Call("VerifyStartup", root, backup);
    };
    try
    {
        Call("ApplyPortable", root, backup, stream, plan, prior, check);
        if (fail) throw new IOException("回退未触发。");
    }
    catch (IOException error) when (fail && verified && ReferenceEquals(error.InnerException, injected)) { }
    if (!verified || !saved.SequenceEqual(Snapshot(keep))) throw new IOException("未完整写入或留存文件不一致。");
    if (fail && (!baseline.SequenceEqual(Snapshot(owned)) ||
        candidateFiles.Except(owned, StringComparer.OrdinalIgnoreCase).Any(x => File.Exists(Path.Combine(root, x)))))
        throw new IOException("旧版未完整恢复。");
    if (!fail && !File.Exists(Path.Combine(backup, "verify.json"))) throw new IOException("缺少启动诊断。");
}
Console.WriteLine(JsonSerializer.Serialize(new
{
    previous = old.RootElement.GetProperty("version").GetString(), previous_sha256 = Digest(previous),
    version, restored = owned.Length, installed = candidateFiles.Length + 1, preserved = keep.Length, startup = "PASS"
}));

static string Digest(string path)
{
    using var file = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
}
