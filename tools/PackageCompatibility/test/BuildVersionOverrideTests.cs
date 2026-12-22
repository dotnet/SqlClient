using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

using Xunit;

namespace Microsoft.Data.SqlClient.Tools.PackageCompatibility.Tests;

/// <summary>
/// Verifies that generated package-version constants describe the selected package set.
/// </summary>
public class BuildVersionOverrideTests
{
    /// <summary>
    /// Ensures the generated version constants report the selected packages, including the
    /// Azure extension when explicitly requested.
    /// </summary>
    /// <param name="buildProperties">MSBuild properties to override during build.</param>
    /// <param name="expectedVersions">Expected package label-to-version mappings.</param>
    [Theory]
    [MemberData(nameof(GetVersionPropertyTestCases))]
    public void Build_SelectedPackages_GeneratesMatchingVersionConstants(
        Dictionary<string, string> buildProperties,
        Dictionary<string, string> expectedVersions)
    {
        // Act: Build in an isolated copy so overrides cannot leak into the repository build state.
        BuildArtifacts artifacts = BuildAppWithProperties(buildProperties);

        try
        {
            string generatedVersions = File.ReadAllText(artifacts.GeneratedVersionsFile);

            // Assert: Each selected package has a matching version constant.
            foreach (var kvp in expectedVersions)
            {
                string constantName = GetPackageVersionsConstantName(kvp.Key);
                string expected = $"public const string {constantName} = \"{kvp.Value}\";";
                Assert.Contains(expected, generatedVersions, StringComparison.Ordinal);
            }
        }
        finally
        {
            // Cleanup: Preserve the isolated build only when requested for diagnostics.
            if (!ShouldPreserveTempBuildDirectories())
            {
                TryDeleteDirectory(artifacts.ProjectDirectory);
                TryDeleteDirectory(artifacts.OutputDirectory);
            }
        }
    }

    /// <summary>
    /// Provides the default SqlClient 8.0.0 package set with and without the optional Azure package.
    /// </summary>
    /// <returns>
    /// Theory data containing MSBuild override properties and expected generated version values.
    /// </returns>
    public static TheoryData<Dictionary<string, string>, Dictionary<string, string>>
        GetVersionPropertyTestCases()
    {
        var defaults = new Dictionary<string, string>
        {
            { "Abstractions", "8.0.0" },
            { "AKV Provider", "8.0.0" },
            { "Logging", "8.0.0" },
            { "SqlClient", "8.0.0" },
            { "SqlServer", "1.0.0" }
        };

        return new TheoryData<Dictionary<string, string>, Dictionary<string, string>>
        {
            { new(), defaults },
            { new() { { "AzureVersion", "8.0.0" } }, new(defaults) { { "Azure", "8.0.0" } } }
        };
    }

    /// <summary>
    /// Builds an isolated copy of the PackageCompatibility project with optional version override
    /// properties and returns paths to relevant build artifacts.
    /// </summary>
    /// <param name="properties">MSBuild properties passed via <c>-p:</c> arguments.</param>
    /// <returns>Paths to the isolated workspace, output folder, and generated versions file.</returns>
    private static bool ShouldPreserveTempBuildDirectories()
    {
        string? preserve = Environment.GetEnvironmentVariable("PACKAGECOMPATIBILITY_PRESERVE_TEMP");
        return string.Equals(preserve, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preserve, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static BuildArtifacts BuildAppWithProperties(Dictionary<string, string> properties)
    {
        // Locate and clone the package-compatibility subtree so test builds are hermetic.
        string packageCompatibilityDir = GetPackageCompatibilityDirectory();
        string tempProjectDir = Path.Combine(Path.GetTempPath(), $"PackageCompatibilityProject_{Guid.NewGuid():N}");
        string tempOutputDir = Path.Combine(Path.GetTempPath(), $"PackageCompatibility_{Guid.NewGuid():N}");

        CopyDirectory(packageCompatibilityDir, tempProjectDir);

        // Create an empty packages/ directory so NuGet.config source path remains valid.
        Directory.CreateDirectory(Path.Combine(tempProjectDir, "packages"));
        Directory.CreateDirectory(tempOutputDir);

        string copiedProjectFile = Path.Combine(tempProjectDir, "src", "PackageCompatibility.csproj");
        string generatedVersionsFile = Path.Combine(tempProjectDir, "src", "obj", "Release", "net10.0", "PackageVersions.g.cs");

        // Build with explicit property overrides; MSBuild treats these as highest-priority values.
        var buildArgs = new List<string>
        {
            "build",
            copiedProjectFile,
            "-c", "Release",
            "-f", "net10.0",
            "-o", tempOutputDir
        };

        // Add requested test case overrides as -p:<Name>=<Value> arguments.
        foreach (var kvp in properties)
        {
            buildArgs.Add($"-p:{kvp.Key}={kvp.Value}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

#if NET
        foreach (string buildArg in buildArgs)
        {
            psi.ArgumentList.Add(buildArg);
        }
#else
        psi.Arguments = string.Join(" ", buildArgs.Select(QuoteArgument));
#endif

        using (var process = Process.Start(psi))
        {
            if (process == null)
            {
                throw new InvalidOperationException("Failed to start build process");
            }

            string stdout = string.Empty;
            string stderr = string.Empty;

#if NET
            bool completed = process.WaitForExit(TimeSpan.FromSeconds(60));
            if (!completed)
            {
                process.Kill();
                throw new InvalidOperationException("Build timed out after 60 seconds");
            }

            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();
#else
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            bool completed = process.WaitForExit(60000);
            stdout = stdoutTask.GetAwaiter().GetResult();
            stderr = stderrTask.GetAwaiter().GetResult();
            if (!completed)
            {
                process.Kill();
                throw new InvalidOperationException("Build timed out after 60 seconds");
            }
#endif

            // Fail fast with full command/stdout/stderr context for easy diagnosis.
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Build failed with exit code {process.ExitCode}.\n" +
                    $"Command: dotnet {string.Join(" ", buildArgs)}\n" +
                    $"Output:\n{stdout}\n" +
                    $"Errors:\n{stderr}");
            }
        }

        // Validate that the generator actually produced its output file.
        Assert.True(File.Exists(generatedVersionsFile), $"Generated versions file not found at {generatedVersionsFile}");

        return new BuildArtifacts(tempProjectDir, tempOutputDir, generatedVersionsFile);
    }

    /// <summary>
    /// Maps human-readable package labels used in test vectors to generated constant names in
    /// <c>PackageVersions.g.cs</c>.
    /// </summary>
    /// <param name="packageLabel">Package label used by test case data.</param>
    /// <returns>Generated constant name expected in <c>PackageVersions.g.cs</c>.</returns>
    private static string GetPackageVersionsConstantName(string packageLabel)
    {
        // Keep human-readable labels in test cases while asserting exact generated symbol names.
        return packageLabel switch
        {
            "Abstractions" => "MicrosoftDataSqlClientExtensionsAbstractions",
            "AKV Provider" => "MicrosoftDataSqlClientAlwaysEncryptedAzureKeyVaultProvider",
            "Azure" => "MicrosoftDataSqlClientExtensionsAzure",
            "Logging" => "MicrosoftDataSqlClientInternalLogging",
            "SqlClient" => "MicrosoftDataSqlClient",
            "SqlServer" => "MicrosoftSqlServerServer",
            _ => throw new InvalidOperationException($"Unsupported package label '{packageLabel}'.")
        };
    }

    /// <summary>
    /// Recursively copies the source tree into an isolated workspace, excluding generated artifacts
    /// and test folders that can destabilize isolated build behavior.
    /// </summary>
    /// <param name="sourceDirectory">Source directory to copy.</param>
    /// <param name="destinationDirectory">Destination directory for the isolated copy.</param>
    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        // Copy source tree into temp workspace while excluding volatile build/test folders.
        Directory.CreateDirectory(destinationDirectory);

        foreach (string directory in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relativePath = GetRelativePath(sourceDirectory, directory);
            if (ShouldSkip(relativePath))
            {
                continue;
            }

            Directory.CreateDirectory(Path.Combine(destinationDirectory, relativePath));
        }

        foreach (string file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relativePath = GetRelativePath(sourceDirectory, file);
            if (ShouldSkip(relativePath))
            {
                continue;
            }

            string destinationFile = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(file, destinationFile, overwrite: true);
        }
    }

    /// <summary>
    /// Determines whether a relative path should be excluded from the isolated workspace copy.
    /// </summary>
    /// <param name="relativePath">Path relative to the copy source root.</param>
    /// <returns><see langword="true"/> when the path should be skipped; otherwise <see langword="false"/>.</returns>
    private static bool ShouldSkip(string relativePath)
    {
        // Ignore generated artifacts and the test project itself to avoid recursive/self-copy issues.
        string normalizedPath = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string[] segments = normalizedPath.Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

        foreach (string segment in segments)
        {
            if (segment.Equals("bin", StringComparison.Ordinal)
                || segment.Equals("obj", StringComparison.Ordinal)
                || segment.Equals("packages", StringComparison.Ordinal)
                || segment.Equals("test", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves and validates the repository path for the PackageCompatibility subtree that contains
    /// the source project and central package-management files.
    /// </summary>
    /// <returns>Absolute path to the PackageCompatibility subtree root.</returns>
    private static string GetPackageCompatibilityDirectory()
    {
        // Resolve the PackageCompatibility folder relative to the running test assembly.
        string testDir = Path.GetDirectoryName(typeof(BuildVersionOverrideTests).Assembly.Location)
            ?? throw new InvalidOperationException("Cannot determine test assembly directory");

        string packageCompatibilityDir = Path.Combine(testDir, "..", "..", "..", "..");

        packageCompatibilityDir = Path.GetFullPath(packageCompatibilityDir);

        if (!Directory.Exists(packageCompatibilityDir))
        {
            throw new InvalidOperationException(
                $"PackageCompatibility directory not found at {packageCompatibilityDir}.\n" +
                $"Test assembly location: {testDir}\n" +
                $"Calculated package compat dir: {Path.GetFullPath(packageCompatibilityDir)}");
        }

        // Ensure the expected project file exists before attempting to build.
        string csprojFile = Path.Combine(packageCompatibilityDir, "src", "PackageCompatibility.csproj");
        if (!File.Exists(csprojFile))
        {
            throw new InvalidOperationException(
                $"Project file not found at {csprojFile}.\n" +
                $"Expected to find PackageCompatibility.csproj in {packageCompatibilityDir}/src");
        }

        return packageCompatibilityDir;
    }

    /// <summary>
    /// Paths to the isolated build workspace and generated version artifacts for a single test run.
    /// </summary>
    /// <param name="ProjectDirectory">Root of the isolated copied project tree.</param>
    /// <param name="OutputDirectory">Build output directory for binaries.</param>
    /// <param name="GeneratedVersionsFile">Path to generated <c>PackageVersions.g.cs</c>.</param>
    private sealed record BuildArtifacts(string ProjectDirectory, string OutputDirectory, string GeneratedVersionsFile);

#if !NET
    /// <summary>
    /// Quotes a single command-line argument for use with <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/>
    /// on .NET Framework, where <c>ArgumentList</c> is unavailable.
    /// Wraps the value in double-quotes and escapes any embedded double-quotes.
    /// </summary>
    /// <param name="arg">The argument to quote.</param>
    /// <returns>The argument, quoted if it contains whitespace or double-quote characters.</returns>
    private static string QuoteArgument(string arg)
    {
        if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
        {
            return arg;
        }

        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
#endif

    /// <summary>
    /// Returns the relative path from <paramref name="relativeTo"/> to <paramref name="path"/>.
    /// Polyfills <see cref="Path.GetRelativePath"/> which is unavailable on .NET Framework.
    /// </summary>
    private static string GetRelativePath(string relativeTo, string path)
    {
#if NET
        return Path.GetRelativePath(relativeTo, path);
#else
        // Ensure the base URI ends with a separator so MakeRelativeUri treats it as a directory.
        string baseStr = relativeTo.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Uri baseUri = new Uri(baseStr);
        Uri targetUri = new Uri(path);
        return Uri.UnescapeDataString(baseUri.MakeRelativeUri(targetUri).ToString())
            .Replace('/', Path.DirectorySeparatorChar);
#endif
    }
}
