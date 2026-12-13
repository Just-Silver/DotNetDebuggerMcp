using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SharedTestSupport;

/// <summary>
/// 绑定诊断夹具来源收据校验：夹具 exe 启动前验证 build-binding-diagnostic-fixtures.ps1 写入的
/// fixture-provenance.json（源码指纹 + 逐文件哈希），缺证、源码漂移或产物被改都在启动前显式失败，
/// 不以目录/文件存在作为可用依据（否则 git 忽略的旧回退产物会被误加载）。
/// 收据结构与指纹算法必须与脚本侧逐字一致（脚本 $SourceRoots / Get-SourceFingerprint）。
/// </summary>
internal static class BindingFixtureProvenance
{
    /// <summary>指向夹具产物根（build-binding-diagnostic-fixtures.ps1 的 -ArtifactsPath）。</summary>
    public const string EnvironmentVariable = "SHARPSIGHT_BINDING_FIXTURES";

    public const string ReceiptFileName = "fixture-provenance.json";

    private const int ExpectedSchema = 1;

    // 指纹覆盖夹具直接源码及其嵌入的 Agent 库源码——任一变动都要求重建夹具，否则测试跑的是旧产物。
    private static readonly string[] SourceRoots =
    [
        "tests/Fixtures/WpfBindingDiagnosticSample",
        "tests/Fixtures/AvaloniaBindingSample",
        "tests/Fixtures/VisualProbes",
        "src/SharpSight.Agent.Core",
        "src/SharpSight.Agent.Wpf",
        "src/SharpSight.Agent.Avalonia",
    ];

    private static readonly ConcurrentDictionary<string, string> VerifiedArtifacts = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> Fingerprints = new(StringComparer.Ordinal);

    /// <summary>
    /// 校验来源收据通过后返回夹具 exe 绝对路径；否则抛 <see cref="InvalidOperationException"/>，
    /// 用例在启动夹具前即失败并携带原因。
    /// </summary>
    /// <param name="artifactKey">收据中的变体键，如 wpf/net8.0-windows、avalonia/11.3.0。</param>
    /// <param name="exeRelativeToArtifactsRoot">exe 相对产物根的路径（分隔符任意）。</param>
    public static string RequireVerifiedExe(string artifactKey, string exeRelativeToArtifactsRoot)
        => RequireVerifiedExe(ArtifactsRoot(), artifactKey, exeRelativeToArtifactsRoot);

    /// <summary>
    /// 指定产物根的校验入口（NuGet 消费轴等独立根）；缓存键含根路径，
    /// 避免与默认根下同名变体的已校验结果串用。
    /// </summary>
    public static string RequireVerifiedExe(string artifactsRoot, string artifactKey, string exeRelativeToArtifactsRoot)
        => RequireVerifiedExe(artifactsRoot, artifactKey, exeRelativeToArtifactsRoot, SourceRoots);

    /// <summary>
    /// 指定产物根与指纹根清单的校验入口（Startup Hook 轴等收据根不同的矩阵）；
    /// 缓存键含根与清单，避免不同清单的同名变体串用。
    /// </summary>
    public static string RequireVerifiedExe(string artifactsRoot, string artifactKey, string exeRelativeToArtifactsRoot,
        IReadOnlyList<string> sourceRoots)
        => VerifiedArtifacts.GetOrAdd(
            string.Join('|', Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactsRoot)), artifactKey,
                string.Join(';', sourceRoots)),
            _ => Verify(artifactsRoot, artifactKey, exeRelativeToArtifactsRoot, sourceRoots));

    private static string Verify(string artifactsRoot, string artifactKey, string exeRelativeToArtifactsRoot,
        IReadOnlyList<string> sourceRoots)
    {
        var root = artifactsRoot;
        var exeRelative = Normalize(exeRelativeToArtifactsRoot);
        var receiptPath = Path.Combine(root, ReceiptFileName);
        if (!File.Exists(receiptPath))
        {
            throw new InvalidOperationException(
                $"缺少夹具来源收据 {receiptPath}：无来源证据，拒绝启动夹具（可能命中陈旧回退产物）。" +
                $"请先运行对应夹具构建脚本（tests/Fixtures/build-binding-diagnostic-fixtures.ps1 或 " +
                $"build-nuget-visual-fixtures.ps1）并以 -ArtifactsPath {root} 指向本目录。");
        }

        using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
        var document = receipt.RootElement;
        if (!document.TryGetProperty("schema", out var schema) || schema.GetInt32() != ExpectedSchema)
        {
            throw new InvalidOperationException(
                $"夹具来源收据格式版本不符（期望 {ExpectedSchema}）：{receiptPath}。请重新运行构建脚本。");
        }

        var recordedFingerprint = document.TryGetProperty("sourceFingerprint", out var fingerprint)
            ? fingerprint.GetString()
            : null;
        var currentFingerprint = CurrentSourceFingerprint(sourceRoots);
        if (!string.Equals(recordedFingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"夹具源码指纹不符：收据 {recordedFingerprint ?? "<缺失>"}，当前源码 {currentFingerprint}。" +
                "产物与当前来源不一致（陈旧），请重新运行 build-binding-diagnostic-fixtures.ps1。");
        }

        if (!document.TryGetProperty("artifacts", out var artifacts) ||
            !artifacts.TryGetProperty(artifactKey, out var entry))
        {
            throw new InvalidOperationException(
                $"夹具来源收据缺少条目 {artifactKey}（{receiptPath}）：本次构建未产出该变体，请重新运行构建脚本。");
        }

        if (!entry.TryGetProperty("exe", out var exeElement) ||
            !string.Equals(Normalize(exeElement.GetString()), exeRelative, StringComparison.Ordinal))
        {
            var recorded = entry.TryGetProperty("exe", out var recordedExe)
                ? Normalize(recordedExe.GetString())
                : "<缺失>";
            throw new InvalidOperationException(
                $"脚本与测试的夹具布局约定不一致：收据 {recorded}，测试期望 {exeRelative}。");
        }

        if (!entry.TryGetProperty("files", out var files))
        {
            throw new InvalidOperationException($"夹具来源收据条目 {artifactKey} 缺少产物清单。");
        }

        var exeCovered = false;
        foreach (var file in files.EnumerateObject())
        {
            var relative = Normalize(file.Name);
            if (string.Equals(relative, exeRelative, StringComparison.Ordinal)) exeCovered = true;
            var fullPath = ResolveUnderArtifactsRoot(root, relative);
            if (!File.Exists(fullPath))
            {
                throw new InvalidOperationException(
                    $"夹具产物缺失（未构建或被清理）：{fullPath}。请重新运行构建脚本。");
            }
            var actual = HashFile(fullPath);
            if (!string.Equals(actual, file.Value.GetString(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"夹具产物与收据哈希不符（陈旧或被改）：{relative}。" +
                    "请重新运行 build-binding-diagnostic-fixtures.ps1。");
            }
        }

        if (!exeCovered)
        {
            throw new InvalidOperationException($"夹具来源收据产物清单未包含 exe：{exeRelative}。");
        }

        return ResolveUnderArtifactsRoot(root, exeRelative);
    }

    // 清单路径来自收据 JSON，限定解析在所选产物根内，拒绝 ../ 或绝对路径越界读取无关文件。
    private static string ResolveUnderArtifactsRoot(string artifactsRoot, string relative)
    {
        var combined = Path.GetFullPath(Path.Combine(artifactsRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactsRoot)) + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"夹具来源收据清单路径越出产物根，拒绝读取：{relative}");
        }
        return combined;
    }

    private static string ArtifactsRoot()
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(RepositoryRoot(), "tests", "TestData", "BindingDiagnostics")
            : Path.GetFullPath(configured);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DotNetDebuggerMcp.slnx")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName
            ?? throw new InvalidOperationException("未找到仓库根（DotNetDebuggerMcp.slnx）。");
    }

    private static string CurrentSourceFingerprint(IReadOnlyList<string> sourceRoots)
        => Fingerprints.GetOrAdd(string.Join(';', sourceRoots),
            _ => ComputeSourceFingerprint(RepositoryRoot(), sourceRoots));

    private static string ComputeSourceFingerprint(string repositoryRoot, IReadOnlyList<string> sourceRoots)
    {
        var paths = new List<string>();
        foreach (var sourceRoot in sourceRoots)
        {
            var directory = Path.Combine(repositoryRoot, sourceRoot.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(directory))
            {
                throw new InvalidOperationException($"夹具来源目录不存在：{directory}");
            }
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/');
                if (relative.Split('/').Any(segment =>
                        segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        segment.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                paths.Add(relative);
            }
        }

        // 与脚本侧相同：按序拼 "路径\nsha256\n" 再整体取哈希，顺序与换行必须逐字一致。
        paths.Sort(StringComparer.Ordinal);
        var builder = new StringBuilder();
        foreach (var relative in paths)
        {
            builder.Append(relative).Append('\n')
                .Append(HashFile(Path.Combine(repositoryRoot, relative.Replace('/', Path.DirectorySeparatorChar))))
                .Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Normalize(string? path) => (path ?? string.Empty).Replace('\\', '/');
}
