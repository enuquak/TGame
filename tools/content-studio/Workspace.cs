using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TGame;
using YamlDotNet.RepresentationModel;

sealed class Workspace
{
    private static readonly Dictionary<string, string> Sections = new(StringComparer.Ordinal)
    {
        ["monsters"] = "monsterTemplates",
        ["encounters"] = "encounters",
        ["levels"] = "levels",
        ["stories"] = "stories",
        ["world"] = "scenes",
        ["skills"] = "sceneSpace",
        ["quests"] = "quests"
    };

    private readonly string directory;
    public string Entrypoint => Path.Combine(directory, ServerConfiguration.FileName);

    private readonly JsonObject? publishedQuests;
    private readonly bool draftWorkspace;
    private const string DraftMarker = ".content-studio-draft";

    public Workspace(string? config, string? draft, string? published)
    {
        if (published is not null)
        {
            var baseline = new SortedDictionary<string, byte[]> { ["quests.yaml"] = File.ReadAllBytes(published) };
            publishedQuests = YamlData.Mapping(baseline, "quests.yaml", "quests");
        }
        var path = config ?? FindRepositoryConfig();
        if (Directory.Exists(path))
        {
            path = Path.Combine(path, ServerConfiguration.FileName);
        }
        if (!File.Exists(path) || Path.GetFileName(path) != ServerConfiguration.FileName)
        {
            throw new FileNotFoundException("请选择存在的 server.yaml 配置入口。", path);
        }

        directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (draft != null)
        {
            var destination = Path.GetFullPath(draft);
            if (Directory.Exists(destination) || File.Exists(destination))
            {
                throw new IOException("草稿目录必须是新路径。");
            }
            var files = Capture();
            Directory.CreateDirectory(destination);
            WriteCopy(destination, files);
            File.WriteAllText(Path.Combine(destination, DraftMarker), Entrypoint);
            directory = destination;
        }
        draftWorkspace = File.Exists(Path.Combine(directory, DraftMarker));
    }

    private static string FindRepositoryConfig()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, ServerConfiguration.ConfigurationPath);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }
        throw new FileNotFoundException("请使用 --config 指定仓库的 server.yaml。");
    }

    private SortedDictionary<string, byte[]> Capture()
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*.yaml"))
        {
            files.Add(Path.GetFileName(path), File.ReadAllBytes(path));
        }
        return files;
    }

    private static string Version(SortedDictionary<string, byte[]> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, bytes) in files)
        {
            hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
            hash.AppendData(SHA256.HashData(bytes));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteCopy(string destination, SortedDictionary<string, byte[]> files)
    {
        foreach (var (name, bytes) in files)
        {
            File.WriteAllBytes(Path.Combine(destination, name), bytes);
        }
    }

    private static string FileFor(string key) => key is "world" or "skills" ? "scene.yaml" : key + ".yaml";

    private static JsonObject Levels(SortedDictionary<string, byte[]> files)
    {
        if (!YamlData.Includes(files, ServerConfiguration.FileName, "levels.yaml", []))
        {
            return new JsonObject();
        }
        return YamlData.Mapping(files, "levels.yaml", "levels");
    }

    public object Read(string key) => Snapshot(key, Capture());

    private static object Snapshot(string key, SortedDictionary<string, byte[]> files)
    {
        var root = Sections[key];
        var data = YamlData.Mapping(files, FileFor(key), root);
        var levels = Levels(files);
        if (key == "skills")
        {
            data = SkillMapping.Read(data, levels.Count > 0);
        }
        var templates = YamlData.Mapping(files, "monsters.yaml", Sections["monsters"]);
        var scenes = YamlData.Mapping(files, "scene.yaml", "scenes");
        var encounters = YamlData.Mapping(files, "encounters.yaml", Sections["encounters"]);
        var dungeons = scenes.Where(pair => (string?)pair.Value?["kind"] == "Dungeon")
            .Select(pair => pair.Key).ToArray();
        var items = YamlData.Mapping(files, "items.yaml", "items");
        var quests = YamlData.Mapping(files, "quests.yaml", "quests");
        var sceneSpace = YamlData.Mapping(files, "scene.yaml", "sceneSpace");
        sceneSpace["halfExtent"] ??= new SceneSpaceOptions().HalfExtent;
        return new { data, version = Version(files), refs = new { dungeons, templates, scenes, encounters, items, quests, sceneSpace, levels } };
    }

    private static void Prepare(string key, SectionUpdate update, SortedDictionary<string, byte[]> files)
    {
        var root = Sections[key];
        var file = FileFor(key);
        ArgumentNullException.ThrowIfNull(update.Data);
        CheckVersion(files, update.Version);
        if (!YamlData.Includes(files, ServerConfiguration.FileName, file, []))
        {
            throw new InvalidDataException($"当前入口尚未 include {file}。");
        }
        files.TryGetValue(file, out var original);
        var replacement = update.Data;
        if (key == "skills")
        {
            replacement = SkillMapping.Apply(YamlData.Mapping(files, file, root), replacement, Levels(files).Count > 0);
        }
        files[file] = YamlData.Replace(original, root, replacement);
    }

    private static ServerConfiguration Validate(SortedDictionary<string, byte[]> files)
    {
        var candidate = Directory.CreateTempSubdirectory("tgame-studio-");
        try
        {
            WriteCopy(candidate.FullName, files);
            return new ServerConfiguration(Path.Combine(candidate.FullName, ServerConfiguration.FileName));
        }
        finally
        {
            candidate.Delete(recursive: true);
        }
    }

    private static ServerConfiguration ValidateSection(string key, SortedDictionary<string, byte[]> files)
    {
        var config = Validate(files);
        if (key == "quests")
        {
            var npcs = config.Scenes.Values.SelectMany(scene => scene.Spawns)
                .Where(spawn => spawn.Kind == SpawnKind.Npc).Select(spawn => spawn.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, quest) in config.Quests)
            {
                foreach (var step in quest.Steps)
                {
                    if (step.Source == QuestEventSource.Talk && !npcs.Contains(step.Target))
                    {
                        throw new InvalidDataException($"{id} 的 Talk 目标 {step.Target} 未定义。");
                    }
                }
            }
        }
        return config;
    }

    public ServerConfiguration Preview(string key, SectionUpdate update)
    {
        var files = Capture();
        Prepare(key, update, files);
        return ValidateSection(key, files);
    }

    public object Review(string key, SectionUpdate update)
    {
        var files = Capture();
        var file = FileFor(key);
        files.TryGetValue(file, out var before);
        Prepare(key, update, files);
        ValidateSection(key, files);
        var original = Encoding.UTF8.GetString(before ?? []).ReplaceLineEndings("\n").Split('\n');
        var next = Encoding.UTF8.GetString(files[file]).ReplaceLineEndings("\n").Split('\n');
        int start = 0;
        while (start < Math.Min(original.Length, next.Length) && original[start] == next[start])
        {
            start++;
        }
        int end = 0;
        while (end < Math.Min(original.Length, next.Length) - start && original[^(end + 1)] == next[^(end + 1)])
        {
            end++;
        }
        var lines = original[start..(original.Length - end)].Select(line => "- " + line)
            .Concat(next[start..(next.Length - end)].Select(line => "+ " + line));
        return new { diff = string.Join("\n", lines.Prepend($"{file} · 第 {start + 1} 行")) };
    }

    public CompatibilityReport Compatibility(SectionUpdate update)
    {
        CheckVersion(Capture(), update.Version);
        return QuestCompatibility.Compare(publishedQuests, update.Data, draftWorkspace);
    }

    public object Save(string key, SectionUpdate update)
    {
        var root = Sections[key];
        ArgumentNullException.ThrowIfNull(update.Data);
        var file = FileFor(key);
        // 多个制作台实例共享同一工作区写锁；外部编辑器的修改通过内容指纹检测。
        var identity = OperatingSystem.IsWindows() ? directory.ToUpperInvariant() : directory;
        using var mutex = new Mutex(false, "TGame.ContentStudio." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        try
        {
            if (!mutex.WaitOne(0))
            {
                throw new WorkspaceConflict("工作区正在保存，请稍后重新加载。");
            }
        }
        catch (AbandonedMutexException)
        {
            // 上次进程退出，当前线程已获得写锁，仍须核对全量指纹。
        }

        try
        {
            var files = Capture();
            Prepare(key, update, files);
            ValidateSection(key, files);
            if (key == "quests" && !draftWorkspace && !QuestCompatibility.Compare(publishedQuests, update.Data, false).CanPublish)
            {
                throw new InvalidDataException("发布兼容检查未通过。请查看进度影响，或在独立草稿工作区保存。");
            }
            var temp = Path.Combine(directory, $".{key}.{Guid.NewGuid():N}.tmp");
            try
            {

                var result = Snapshot(key, files);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(files[file]);
                    stream.Flush(flushToDisk: true);
                }

                CheckVersion(Capture(), update.Version);
                File.Move(temp, Path.Combine(directory, file), overwrite: true);
                return result;
            }
            finally
            {
                File.Delete(temp);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void CheckVersion(SortedDictionary<string, byte[]> files, string expected)
    {
        if (Version(files) != expected)
        {
            throw new WorkspaceConflict("磁盘配置已变化。请保留当前草稿，重新载入后合并。");
        }
    }
}
