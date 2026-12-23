using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Utils.File.Abstract;

namespace Soenneker.Quark.Gen.Validation.BuildTasks;

// Keep a single snapshot per project output outside bin/obj so a clean can reuse unchanged Razor work.
internal sealed class ValidationCache(string archive, string key, string output, string razor)
{
    internal static ValidationCache? Create(Dictionary<string, string> args, string output, CancellationToken token)
    {
        if (!args.TryGetValue("--cache", out string? enabled) || enabled != "true" ||
            !args.TryGetValue("--razor-output", out string? razor) || !args.ContainsKey("--sdk"))
            return null;
        try
        {
            if (!File.ReadLines(args["--razor"]).Any(line => !string.IsNullOrWhiteSpace(line)) ||
                !File.ReadLines(args["--additional"]).Any(line => line.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)))
                return null;
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (root.Length == 0) return null;
            string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output)));
            string path = Path.Combine(root, "Soenneker", "Quark", "Validation", name + ".zip");
            return new ValidationCache(path, Fingerprint(args, token), output, Path.GetFullPath(razor));
        }
        catch (Exception e) when (IsCacheError(e)) { return null; }
    }

    private static string Fingerprint(Dictionary<string, string> args, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        void AddFile(string path)
        {
            token.ThrowIfCancellationRequested();
            Add(Path.GetFullPath(path));
            using FileStream stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }

        Add(Environment.Version.ToString());
        Add(Environment.CurrentDirectory);
        Add(System.Globalization.CultureInfo.CurrentCulture.Name);
        foreach ((string option, string value) in args)
        {
            Add(option);
            Add(value);
            if (option is "--sdk" or "--cache" or "--output" or "--razor-output") continue;
            AddFile(value);
            if (option is "--features" or "--defines") continue;
            foreach (string path in File.ReadLines(value))
                if (!string.IsNullOrWhiteSpace(path)) AddFile(path);
        }

        string compiler = Path.Combine(args["--sdk"], "Roslyn", "bincore");
        foreach (string file in new[] { "csc.deps.json", "csc.runtimeconfig.json", "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
            AddFile(Path.Combine(compiler, file));
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll").Order(StringComparer.Ordinal))
            AddFile(file);
        AddFile(Path.Combine(AppContext.BaseDirectory, "razor", "Soenneker.Quark.Gen.Validation.RazorDiscovery.dll"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal async ValueTask<bool> Restore(IFileUtil files, CancellationToken token)
    {
        try
        {
            if (!await files.Exists(archive, token)) return false;
            using ZipArchive zip = ZipFile.OpenRead(archive);
            if (zip.Entries.Count < 2 || zip.Entries[0].FullName != key) return false;
            await files.CreateDirectory(razor, token);
            await files.CreateDirectory(Path.GetDirectoryName(output)!, token);
            string[] paths = new string[zip.Entries.Count - 2];
            for (int i = 0; i < paths.Length; i++)
            {
                paths[i] = Path.Combine(razor, "Razor-" + i + ".g.cs");
                await RestoreFile(zip.Entries[i + 2], paths[i]);
            }
            await RestoreFile(zip.Entries[1], output);
            await Write(Path.Combine(razor, "sources.txt"), string.Join(Environment.NewLine, paths));
            return true;
        }
        catch (Exception e) when (IsCacheError(e)) { return false; }

        async ValueTask RestoreFile(ZipArchiveEntry entry, string destination)
        {
            token.ThrowIfCancellationRequested();
            using var reader = new StreamReader(entry.Open());
            await Write(destination, await reader.ReadToEndAsync(token));
        }

        async ValueTask Write(string path, string text)
        {
            if (!await GeneratedFile.Matches(path, text, files, token))
                await files.WriteAtomically(path, text, cancellationToken: token);
        }
    }

    internal void Save(Dictionary<string, string> args, CancellationToken token)
    {
        string temporary = archive + "." + Guid.NewGuid() + ".tmp";
        try
        {
            // Never associate outputs with inputs edited while the compiler was running.
            if (Fingerprint(args, token) != key) return;
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            using (ZipArchive zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                zip.CreateEntry(key);
                zip.CreateEntryFromFile(output, "Validation.g.cs", CompressionLevel.Fastest);
                foreach (string path in File.ReadLines(Path.Combine(razor, "sources.txt")))
                {
                    token.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(path, Path.GetFileName(path), CompressionLevel.Fastest);
                }
            }
            File.Move(temporary, archive, overwrite: true);
        }
        catch (Exception e) when (IsCacheError(e)) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (IsCacheError(e)) { }
        }
    }

    private static bool IsCacheError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException;
}
