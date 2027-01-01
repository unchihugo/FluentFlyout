// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace FluentFlyout.Tests;

internal static class ResolverBuildVerification
{
    private static readonly Guid Sha256SourceHash = new("8829d00f-11b8-4213-878b-770e8597ac16");

    public static string FindProjectDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string project = Path.Combine(directory.FullName, "FluentFlyoutWPF");
            if (File.Exists(Path.Combine(project, "FluentFlyout.csproj"))
                && File.Exists(Path.Combine(directory.FullName, "FluentFlyout.Tests", "FluentFlyout.Tests.csproj")))
                return project;
        }

        throw new InvalidOperationException("Cannot locate the current source checkout from the test output directory.");
    }

    public static void Verify(string assemblyPath, string projectDirectory)
    {
        using var assembly = File.OpenRead(assemblyPath);
        using var pe = new PEReader(assembly);
        if (!pe.TryOpenAssociatedPortablePdb(assemblyPath, path => File.Exists(path) ? File.OpenRead(path) : null,
                out var provider, out _))
            throw Stale("The running application's matching portable PDB is missing.");

        using (provider)
        {
            var reader = provider!.GetMetadataReader();
            var documents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            const string projectMarker = @"\FluentFlyoutWPF\";
            foreach (var handle in reader.Documents)
            {
                var document = reader.GetDocument(handle);
                string path = reader.GetString(document.Name).Replace('/', '\\');
                int marker = path.LastIndexOf(projectMarker, StringComparison.OrdinalIgnoreCase);
                if (marker < 0) continue;

                string relative = path[(marker + projectMarker.Length)..];
                if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || IsBuildOutput(relative))
                    continue;
                if (Path.IsPathRooted(relative) || relative.Split('\\').Any(part => part is "." or ".."))
                    throw Stale($"The PDB contains an invalid source path: {relative}.");
                if (document.Hash.IsNil || reader.GetGuid(document.HashAlgorithm) != Sha256SourceHash)
                    throw Stale($"The PDB lacks a supported source checksum for {relative}.");

                byte[] checksum = reader.GetBlobBytes(document.Hash);
                if (documents.TryGetValue(relative, out byte[]? previous) && !previous.SequenceEqual(checksum))
                    throw Stale($"The PDB contains conflicting source checksums for {relative}.");
                documents[relative] = checksum;
            }

            if (documents.Count == 0)
                throw Stale("The PDB does not identify application C# source files.");

            foreach (var (relative, expected) in documents)
            {
                string source = Path.Combine(projectDirectory, relative);
                if (!File.Exists(source))
                    throw Stale($"A compiled source file is missing: {relative}.");
                using var file = File.OpenRead(source);
                if (!SHA256.HashData(file).SequenceEqual(expected))
                    throw Stale($"The compiled source differs from the checkout: {relative}.");
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (string source in Directory.EnumerateFiles(projectDirectory, "*.cs", options))
            {
                string relative = Path.GetRelativePath(projectDirectory, source);
                if (!IsBuildOutput(relative) && !documents.ContainsKey(relative))
                    throw Stale($"A source file is absent from the compiled application: {relative}.");
            }
        }
    }

    private static bool IsBuildOutput(string relative) =>
        relative.StartsWith(@"obj\", StringComparison.OrdinalIgnoreCase)
        || relative.StartsWith(@"bin\", StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException Stale(string detail) =>
        new($"{detail} Rebuild FluentFlyout.Tests before running the detection tests.");
}
