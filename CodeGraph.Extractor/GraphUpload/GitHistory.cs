using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeGraph.Extractor.Publish;

/// <summary>
/// Reads recent git history with the git command line. A folder that is not a git repo gives no commits.
/// </summary>
public static class GitHistory
{
    public const int MaxMessageLength = 200;
    public const int MaxFilesPerCommit = 500;
    public const int MaxMethodsPerCommit = 500;

    private static readonly Regex IssueKey = new(@"\b[A-Z][A-Z0-9_]+-\d+\b", RegexOptions.Compiled);
    private static readonly Regex DiffHeader = new(@"^diff --git a/(?<a>.+?) b/(?<b>.+)$", RegexOptions.Compiled);
    private static readonly Regex HunkHeader = new(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@", RegexOptions.Compiled);

    private static readonly HashSet<string> ContainerKinds = new(StringComparer.Ordinal)
    {
        "Type", "Enum", "Delegate", "Project"
    };

    /// <summary>One member that can overlap a hunk.</summary>
    public sealed record MemberSpan(string Id, int Start, int End);

    /// <summary>
    /// Returns the commits, newest first. Returns an empty list when git is missing or the folder is not a repo.
    /// </summary>
    public static IReadOnlyList<GraphCommitDto> Read
    (
        string solutionDirectory,
        int maxCommits,
        IReadOnlyList<GraphNodeDto> nodes,
        Action<string>? log = null
    )
    {
        if (maxCommits <= 0)
        {
            return [];
        }

        string? inside = RunSingle(solutionDirectory, "rev-parse", "--is-inside-work-tree");
        if (!string.Equals(inside?.Trim(), "true", StringComparison.Ordinal))
        {
            log?.Invoke("Not a git repository. The upload has no commits.");
            return [];
        }

        string prefix = (RunSingle(solutionDirectory, "rev-parse", "--show-prefix") ?? string.Empty).Trim().Replace('\\', '/');
        Dictionary<string, List<MemberSpan>> spans = BuildSpans(nodes, prefix);
        List<GraphCommitDto> commits = [];
        ProcessStartInfo start = CreateStart
        (
            solutionDirectory,
            "-c", "core.quotepath=false",
            "log", "-n", maxCommits.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--no-merges", "--no-color", "--no-ext-diff", "-M", "-p", "--unified=0",
            "--format=%x1e%H%x1f%an%x1f%aI%x1f%s%x1f%b%x1d"
        );
        using Process? process = Process.Start(start);
        if (process is null)
        {
            return [];
        }

        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        CommitBuilder? current = null;
        StringBuilder? header = null;
        string? line;
        while ((line = process.StandardOutput.ReadLine()) is not null)
        {
            if (header is not null)
            {
                header.Append('\n').Append(line);
                if (line.Contains('\x1d'))
                {
                    current = CommitBuilder.FromHeader(header.ToString());
                    header = null;
                }

                continue;
            }

            int marker = line.IndexOf('\x1e');
            if (marker >= 0)
            {
                if (current is not null)
                {
                    commits.Add(current.Build(prefix, spans));
                    current = null;
                }

                header = new StringBuilder(line[(marker + 1)..]);
                if (line.Contains('\x1d'))
                {
                    current = CommitBuilder.FromHeader(header.ToString());
                    header = null;
                }

                continue;
            }

            if (current is null)
            {
                continue;
            }

            Match diff = DiffHeader.Match(line);
            if (diff.Success)
            {
                current.StartFile(diff.Groups["b"].Value);
                continue;
            }

            Match hunk = HunkHeader.Match(line);
            if (hunk.Success)
            {
                int first = int.Parse(hunk.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture);
                int count = hunk.Groups["count"].Success
                    ? int.Parse(hunk.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture)
                    : 1;
                current.AddHunk(first, count == 0 ? first : first + count - 1);
            }
        }

        if (current is not null)
        {
            commits.Add(current.Build(prefix, spans));
        }

        process.WaitForExit();
        return commits;
    }

    /// <summary>
    /// Groups members by their path from the git root. The key uses forward slashes.
    /// </summary>
    public static Dictionary<string, List<MemberSpan>> BuildSpans(IReadOnlyList<GraphNodeDto> nodes, string gitPrefix)
    {
        Dictionary<string, List<MemberSpan>> spans = new(StringComparer.OrdinalIgnoreCase);
        foreach (GraphNodeDto node in nodes)
        {
            if (string.IsNullOrEmpty(node.File)
                || node.Line is null
                || node.LineEnd is null
                || ContainerKinds.Contains(node.Kind))
            {
                continue;
            }

            string key = gitPrefix + node.File;
            if (!spans.TryGetValue(key, out List<MemberSpan>? list))
            {
                list = [];
                spans[key] = list;
            }

            list.Add(new MemberSpan(node.Id, node.Line.Value, node.LineEnd.Value));
        }

        return spans;
    }

    /// <summary>
    /// Returns the ids of members that overlap one of the hunks. A hunk is [start, end] in the new file.
    /// </summary>
    public static IEnumerable<string> Overlapping(IReadOnlyList<MemberSpan> members, IReadOnlyList<(int Start, int End)> hunks)
    {
        foreach (MemberSpan member in members)
        {
            foreach ((int start, int end) in hunks)
            {
                if (start <= member.End && end >= member.Start)
                {
                    yield return member.Id;
                    break;
                }
            }
        }
    }

    public static IReadOnlyList<string> FindIssueKeys(string text) =>
        IssueKey.Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal).ToList();

    private static string? RunSingle(string directory, params string[] args)
    {
        try
        {
            using Process? process = Process.Start(CreateStart(directory, args));
            if (process is null)
            {
                return null;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the current branch name, or the commit sha when HEAD is detached. Returns null without git.
    /// </summary>
    public static string? CurrentRef(string directory)
    {
        string? branch = RunSingle(directory, "rev-parse", "--abbrev-ref", "HEAD")?.Trim();
        if (!string.IsNullOrEmpty(branch) && branch != "HEAD")
        {
            return branch;
        }

        string? sha = RunSingle(directory, "rev-parse", "HEAD")?.Trim();
        return string.IsNullOrEmpty(sha) ? null : sha;
    }

    private static ProcessStartInfo CreateStart(string directory, params string[] args)
    {
        ProcessStartInfo start = new("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    private sealed class CommitBuilder
    {
        private readonly Dictionary<string, List<(int Start, int End)>> _hunksByFile = new(StringComparer.Ordinal);
        private readonly List<string> _files = [];
        private string? _currentFile;

        private CommitBuilder(string sha, string author, string date, string subject, string body)
        {
            Sha = sha;
            Author = author;
            Date = date;
            Subject = subject;
            Body = body;
        }

        public string Sha { get; }

        public string Author { get; }

        public string Date { get; }

        public string Subject { get; }

        public string Body { get; }

        public static CommitBuilder FromHeader(string text)
        {
            int end = text.IndexOf('\x1d');
            string[] parts = (end >= 0 ? text[..end] : text).Split('\x1f');
            return new CommitBuilder
            (
                parts.ElementAtOrDefault(0)?.Trim() ?? string.Empty,
                parts.ElementAtOrDefault(1)?.Trim() ?? string.Empty,
                parts.ElementAtOrDefault(2)?.Trim() ?? string.Empty,
                parts.ElementAtOrDefault(3)?.Trim() ?? string.Empty,
                parts.ElementAtOrDefault(4) ?? string.Empty
            );
        }

        public void StartFile(string path)
        {
            _currentFile = path;
            if (!_hunksByFile.ContainsKey(path))
            {
                _hunksByFile[path] = [];
                _files.Add(path);
            }
        }

        public void AddHunk(int start, int end)
        {
            if (_currentFile is not null)
            {
                _hunksByFile[_currentFile].Add((start, end));
            }
        }

        public GraphCommitDto Build(string gitPrefix, Dictionary<string, List<MemberSpan>> spans)
        {
            string message = Subject.Length <= MaxMessageLength ? Subject : Subject[..MaxMessageLength];
            List<string> methods = [];
            foreach (string file in _files)
            {
                if (spans.TryGetValue(file, out List<MemberSpan>? members) && _hunksByFile[file].Count > 0)
                {
                    methods.AddRange(Overlapping(members, _hunksByFile[file]));
                }
            }

            List<string> files = _files
                .Select(file => !string.IsNullOrEmpty(gitPrefix) && file.StartsWith(gitPrefix, StringComparison.OrdinalIgnoreCase)
                    ? file[gitPrefix.Length..]
                    : file)
                .Take(MaxFilesPerCommit)
                .ToList();
            return new GraphCommitDto
            (
                Sha,
                Author,
                Date,
                message,
                FindIssueKeys(Subject + "\n" + Body),
                files,
                methods.Distinct(StringComparer.Ordinal).Take(MaxMethodsPerCommit).ToList()
            );
        }
    }
}
