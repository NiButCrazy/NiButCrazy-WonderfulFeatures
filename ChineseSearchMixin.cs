using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PCL.Mixin;

namespace PCL.Plugin.NiButCrazy.Mixins;

/// <summary>
/// 改进中文搜索：PCL 原本会把「应用能源」精确匹配到 AE1 的 slug，
/// 在 1.20.1 等版本下搜不到 AE2。这里改为从翻译库统计命中项目最多的
/// 单个英文关键词（例如 applied / mekanism），同时写入 searchText 与
/// curseForgeAltSearchText，让两个平台都按该关键词检索。
/// </summary>
[Mixin("PCL.ModComp")]
internal static class ChineseSearchMixin
{
    private static readonly Regex ChineseRegex = new("[一-鿿]", RegexOptions.Compiled);
    private static readonly Regex WordRegex = new("[A-Za-z0-9]+", RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords =
    [
        "the", "of", "for", "mod", "mods", "and", "forge", "fabric", "quilt", "neoforge",
        "edition", "addon", "api", "compat", "compatibility", "unofficial", "legacy",
        "extended", "life", "stuff", "stuffs", "more", "fix", "fixer", "patch", "port",
        "mc", "minecraft"
    ];

    private static readonly PropertyInfo? ConnectionStringProperty = typeof(ModComp).GetProperty(
        "CompDBConnectionString", BindingFlags.NonPublic | BindingFlags.Static);

    /// <summary>
    /// 记录被改写前的原始中文查询，供结果返回后按原查询重新排序。
    /// </summary>
    private static readonly ConditionalWeakTable<ModComp.CompProjectRequest, string> OriginalQueries = new();

    [Inject("CompProjectsGet", At = MixinAt.Head)]
    private static void RewriteChineseSearch([Arg(0)] ModLoader.LoaderTask<ModComp.CompProjectRequest, int> task)
    {
        try
        {
            var request = task.input;
            if (request is null) return;

            var query = (request.searchText ?? string.Empty).Trim();
            if (query.Length == 0 || !ChineseRegex.IsMatch(query)) return;
            if (request.type is not (ModComp.CompType.Mod or ModComp.CompType.DataPack or ModComp.CompType.ModPack))
                return;

            var keywords = BuildKeywords(query);
            if (string.IsNullOrWhiteSpace(keywords)) return;

            request.searchText = keywords;
            request.curseForgeAltSearchText = keywords;
            lock (OriginalQueries)
            {
                OriginalQueries.Remove(request);
                OriginalQueries.Add(request, query);
            }

            PluginBootstrap.WriteLog($"[Search] 中文搜索改写：{query} -> {keywords}");
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("[Search] 中文搜索改写失败：" + ex);
        }
    }

    /// <summary>
    /// 宿主按改写后的英文关键词完成了结果排序；这里恢复旧版 PCL 的做法，
    /// 按原始中文查询重新计算关联度，避免 beyond 这类宽泛关键词把无关结果排到前面。
    /// </summary>
    [Inject("CompProjectsGet", At = MixinAt.Tail)]
    private static void ReorderResultsByOriginalQuery(
        [Arg(0)] ModLoader.LoaderTask<ModComp.CompProjectRequest, int> task)
    {
        try
        {
            var request = task.input;
            if (request?.storage?.results is not { Count: > 1 } results) return;
            if (request.sort != ModComp.CompSortType.Default) return;

            string? originalQuery;
            lock (OriginalQueries)
            {
                if (!OriginalQueries.TryGetValue(request, out originalQuery)) return;
            }

            if (string.IsNullOrWhiteSpace(originalQuery)) return;

            var scores = new Dictionary<ModComp.CompProject, double>();
            var searchEntries = new List<ModBase.SearchEntry<ModComp.CompProject>>(results.Count);

            double GetDownloadCountMult(ModComp.CompProject project)
            {
                return request.type switch
                {
                    ModComp.CompType.Mod or ModComp.CompType.ModPack => project.FromCurseForge ? 1 : 7,
                    ModComp.CompType.DataPack => project.FromCurseForge ? 10 : 1,
                    ModComp.CompType.ResourcePack or ModComp.CompType.Shader => project.FromCurseForge ? 1 : 5,
                    _ => 1
                };
            }

            foreach (var result in results)
            {
                var baseScore = (result.WikiId > 0 ? 0.2 : 0) +
                                Math.Log10(Math.Max(result.DownloadCount, 1) * GetDownloadCountMult(result)) / 9;
                scores[result] = baseScore;
                searchEntries.Add(new ModBase.SearchEntry<ModComp.CompProject>
                {
                    item = result,
                    searchSource =
                    [
                        new((result.TranslatedName ?? result.RawName ?? string.Empty)
                            .Split('/', StringSplitOptions.RemoveEmptyEntries), 1),
                        new(result.Description ?? string.Empty, 0.05)
                    ]
                });
            }

            var searchResults = ModBase.Search(searchEntries, originalQuery, 101, -1);
            if (searchResults.Count == 0) return;

            var highest = searchResults[0].absoluteRight ? 10 : searchResults[0].similarity;
            foreach (var item in searchResults)
                scores[item.item] += (item.absoluteRight ? 10 : item.similarity) / highest;

            var ordered = scores.OrderByDescending(pair => pair.Value).Select(pair => pair.Key).ToList();
            results.Clear();
            results.AddRange(ordered);
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("[Search] 搜索结果重排失败：" + ex);
        }
    }

    private static string? BuildKeywords(string query)
    {
        var connectionString = GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString)) return null;

        var entries = QueryEntries(connectionString, query);
        if (entries.Count == 0) return null;

        // 仅命中单个项目时返回其完整英文词组（如「应用厨房」-> applied cooking），
        // 避免多个词平局后按字典序取到 applied 而与「应用能源」撞车；
        // 系列查询命中多个项目时仍走下方单关键词逻辑。
        if (entries.Count == 1)
        {
            var words = GetEntryWords(entries[0]);
            return words.Count == 0 ? null : string.Join(" ", words);
        }

        // 较长的精确中文名（如「超越维度」「应用能源」）直接使用该项目的完整英文词组，
        // 优先保证具体项目的检索相关性；两字短词（通用 / 优化 / 皮肤）仍走宽泛主关键词。
        if (query.Length >= 3)
        {
            var exactEntry = entries.FirstOrDefault(entry => GetCanonicalName(entry.ChineseName) == query);
            if (exactEntry is not null)
            {
                var exactWords = GetEntryWords(exactEntry);
                if (exactWords.Count > 0) return string.Join(" ", exactWords);
            }
        }

        // 按 WikiId 去重统计：同一项目无论有多少条翻译记录都只计一次。
        var wordWikiIds = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var englishScores = new Dictionary<string, int>(StringComparer.Ordinal);
        var slugScores = new Dictionary<string, int>(StringComparer.Ordinal);
        var entryTexts = new List<string>(entries.Count);

        foreach (var entry in entries)
        {
            var englishWords = new HashSet<string>(ExtractWords(entry.ChineseName), StringComparer.Ordinal);
            var slugWords = new HashSet<string>(StringComparer.Ordinal);
            var slugText = string.Empty;
            foreach (var slug in entry.CurseForgeSlugs.Concat(entry.ModrinthSlugs))
                slugText += " " + slug.Replace('-', ' ').Replace('_', ' ');
            foreach (var word in ExtractWords(slugText))
                slugWords.Add(word);

            entryTexts.Add((entry.ChineseName + slugText).ToLowerInvariant());

            foreach (var word in englishWords)
            {
                if (!wordWikiIds.TryGetValue(word, out var wikiIds))
                    wordWikiIds[word] = wikiIds = [];
                wikiIds.Add(entry.WikiId);
                englishScores[word] = englishScores.GetValueOrDefault(word) + 1;
            }

            foreach (var word in slugWords)
            {
                if (!wordWikiIds.TryGetValue(word, out var wikiIds))
                    wordWikiIds[word] = wikiIds = [];
                wikiIds.Add(entry.WikiId);
                slugScores[word] = slugScores.GetValueOrDefault(word) + 1;
            }
        }

        if (wordWikiIds.Count == 0) return null;

        // 单项目命中时（如「万用」），长串拼接 slug 会因词长排序胜出却几乎搜不到结果。
        // 用词在命中条目文本中的子串覆盖数作为平局依据：customskinloader 同时出现在
        // 万用皮肤补丁与兼容层条目中，因此优先于 compatibilitylayerforcustomskinloader。
        var substringScores = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var word in wordWikiIds.Keys)
            substringScores[word] = entryTexts.Count(text => text.Contains(word, StringComparison.Ordinal));

        // 只取单个主关键词：Modrinth / CurseForge 按空格分词做 AND，
        // 拼接两个不相交的词（如 mekanism universal）会把结果收窄到空。
        return wordWikiIds
            .Select(pair => new
            {
                Word = pair.Key,
                WikiCount = pair.Value.Count,
                EnglishCount = englishScores.GetValueOrDefault(pair.Key),
                SlugCount = slugScores.GetValueOrDefault(pair.Key),
                SubstringCount = substringScores.GetValueOrDefault(pair.Key)
            })
            .OrderByDescending(item => item.WikiCount)
            .ThenByDescending(item => item.EnglishCount)
            .ThenByDescending(item => item.SlugCount)
            .ThenByDescending(item => item.SubstringCount)
            .ThenByDescending(item => item.Word.Length)
            .ThenBy(item => item.Word, StringComparer.Ordinal)
            .First()
            .Word;
    }

    private static List<CompTranslationEntry> QueryEntries(string connectionString, string query)
    {
        var merged = new Dictionary<int, CompTranslationEntry>();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT DISTINCT WikiId, ChineseName, CurseForgeSlug, ModrinthSlug " +
            "FROM ModTranslation WHERE ChineseName LIKE @p ESCAPE '\\'";
        var escaped = query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        command.Parameters.AddWithValue("@p", $"%{escaped}%");

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var wikiId = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
            var chineseName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var curseForgeSlug = reader.IsDBNull(2) ? null : reader.GetString(2);
            var modrinthSlug = reader.IsDBNull(3) ? null : reader.GetString(3);

            if (!merged.TryGetValue(wikiId, out var entry))
            {
                entry = new CompTranslationEntry(wikiId);
                merged[wikiId] = entry;
            }

            // 同一项目有多行翻译记录：中文名取最长的非空一条，slug 去重后收集。
            if (chineseName.Length > entry.ChineseName.Length)
                entry.ChineseName = chineseName;
            if (!string.IsNullOrWhiteSpace(curseForgeSlug) && !entry.CurseForgeSlugs.Contains(curseForgeSlug))
                entry.CurseForgeSlugs.Add(curseForgeSlug);
            if (!string.IsNullOrWhiteSpace(modrinthSlug) && !entry.ModrinthSlugs.Contains(modrinthSlug))
                entry.ModrinthSlugs.Add(modrinthSlug);
        }

        return merged.Values.ToList();
    }

    private static string? GetConnectionString()
    {
        try
        {
            if (ConnectionStringProperty?.GetValue(null) is string connectionString &&
                !string.IsNullOrWhiteSpace(connectionString))
                return connectionString;
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("[Search] 获取翻译库连接失败：" + ex);
        }

        try
        {
            var cacheDirectory = Path.Combine(ModBase.pathTemp, "Cache");
            if (!Directory.Exists(cacheDirectory)) return null;
            var database = Directory.GetFiles(cacheDirectory, "ModData*.sqlite")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            return database is null ? null : $"Data Source=\"{database}\";Pooling=False";
        }
        catch
        {
            return null;
        }
    }

    private static string GetCanonicalName(string chineseName)
    {
        var index = chineseName.IndexOf(" (", StringComparison.Ordinal);
        var name = index >= 0 ? chineseName[..index] : chineseName;
        return name.Trim();
    }

    private static List<string> GetEntryWords(CompTranslationEntry entry)
    {
        var words = ExtractWords(entry.ChineseName);
        if (words.Count > 0) return words;
        var slugText = string.Join(" ",
            entry.CurseForgeSlugs.Concat(entry.ModrinthSlugs)
                .Select(slug => slug.Replace('-', ' ').Replace('_', ' ')));
        return ExtractWords(slugText);
    }

    private static List<string> ExtractWords(string text)
    {
        var result = new List<string>();
        foreach (Match match in WordRegex.Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length <= 1) continue;
            if (word.All(char.IsDigit)) continue;
            if (StopWords.Contains(word)) continue;
            if (!result.Contains(word)) result.Add(word);
        }

        return result;
    }

    private sealed class CompTranslationEntry(int wikiId)
    {
        public int WikiId { get; } = wikiId;
        public string ChineseName { get; set; } = string.Empty;
        public List<string> CurseForgeSlugs { get; } = [];
        public List<string> ModrinthSlugs { get; } = [];
    }
}
