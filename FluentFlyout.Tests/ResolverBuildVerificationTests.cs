// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using FluentFlyout.Classes.Utils;

namespace FluentFlyout.Tests;

[TestClass]
public sealed class ResolverBuildVerificationTests
{
    private static string AssemblyPath => typeof(MediaPlayerData).Assembly.Location;

    [TestMethod]
    public void CurrentApplicationMatchesItsSource()
    {
        ResolverBuildVerification.Verify(AssemblyPath, ResolverBuildVerification.FindProjectDirectory());
    }

    [TestMethod]
    [DataRow("Changed")]
    [DataRow("Added")]
    [DataRow("Removed")]
    public void RejectsSourceChanges(string change)
    {
        string source = ResolverBuildVerification.FindProjectDirectory();
        string temporary = Path.Combine(Path.GetTempPath(), "FluentFlyout-source-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            string? existingSource = null;
            foreach (string file in Directory.EnumerateFiles(source, "*.cs", options))
            {
                string relative = Path.GetRelativePath(source, file);
                if (relative.StartsWith(@"obj\", StringComparison.OrdinalIgnoreCase)
                    || relative.StartsWith(@"bin\", StringComparison.OrdinalIgnoreCase))
                    continue;
                existingSource ??= relative;
                string destination = Path.Combine(temporary, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            string changed = change == "Added"
                ? "NewSource" + Guid.NewGuid().ToString("N") + ".cs"
                : existingSource ?? throw new InvalidOperationException("No application source files were found.");
            string changedPath = Path.Combine(temporary, changed);
            if (change == "Removed")
                File.Delete(changedPath);
            else
                File.AppendAllText(changedPath, Environment.NewLine);
            var error = Assert.ThrowsExactly<InvalidOperationException>(
                () => ResolverBuildVerification.Verify(AssemblyPath, temporary));
            StringAssert.Contains(error.Message, changed);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RejectsMissingOrMismatchedSymbols(bool useMismatchedSymbols)
    {
        string temporary = Path.Combine(Path.GetTempPath(), "FluentFlyout-pdb-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            string assembly = Path.Combine(temporary, "FluentFlyout.dll");
            File.Copy(AssemblyPath, assembly);
            if (useMismatchedSymbols)
                File.Copy(Path.Combine(AppContext.BaseDirectory, "FluentFlyout.Tests.pdb"),
                    Path.Combine(temporary, "FluentFlyout.pdb"));
            var error = Assert.ThrowsExactly<InvalidOperationException>(
                () => ResolverBuildVerification.Verify(assembly, ResolverBuildVerification.FindProjectDirectory()));
            StringAssert.Contains(error.Message, "matching portable PDB");
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }
}
