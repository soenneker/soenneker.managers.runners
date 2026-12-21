using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Git.Util.Abstract;
using Soenneker.GitHub.Repositories.Releases.Abstract;
using Soenneker.Managers.HashChecking.Abstract;
using Soenneker.Managers.HashSaving.Abstract;
using Soenneker.Managers.NuGetPackage.Abstract;
using Soenneker.Managers.Runners.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Dotnet.NuGet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Managers.Runners;

public sealed class RunnersManager : IRunnersManager
{
    private static readonly Action<ILogger, string, string, string, Exception?> _logAdding =
        LoggerMessage.Define<string, string, string>(LogLevel.Information, default,
            "Adding file to repo if changes are needed for {FileName} in {LibraryName} from {GitRepoUri}...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, string, string, Exception?> _logPushing =
        LoggerMessage.Define<string, string, string>(LogLevel.Information, default,
            "Pushing if changes are needed for {FileName} in {LibraryName} from {GitRepoUri}...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, string, string, Exception?> _logResources =
        LoggerMessage.Define<string, string, string>(LogLevel.Information, default,
            "Pushing if changes are needed for {resourcesRelativeDir} in {LibraryName} from {GitRepoUri}...", new LogDefineOptions { SkipEnabledCheck = true });

    private readonly ILogger<RunnersManager> _logger;
    private readonly IGitUtil _gitUtil;
    private readonly IHashCheckingManager _hashChecker;
    private readonly INuGetPackageManager _packageManager;
    private readonly IHashSavingManager _hashSaver;
    private readonly IGitHubRepositoriesReleasesUtil _releasesUtil;
    private readonly IDotnetNuGetUtil _dotnetNuGetUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IFileUtil _fileUtil;

    private const string _hashFilename = "hash.txt";

    public RunnersManager(ILogger<RunnersManager> logger, IGitUtil gitUtil, IHashCheckingManager hashChecker, INuGetPackageManager packageManager,
        IHashSavingManager hashSaver, IGitHubRepositoriesReleasesUtil releasesUtil, IDotnetNuGetUtil dotnetNuGetUtil, IDirectoryUtil directoryUtil,
        IFileUtil fileUtil)
    {
        _logger = logger;
        _gitUtil = gitUtil;
        _hashChecker = hashChecker;
        _packageManager = packageManager;
        _hashSaver = hashSaver;
        _releasesUtil = releasesUtil;
        _dotnetNuGetUtil = dotnetNuGetUtil;
        _directoryUtil = directoryUtil;
        _fileUtil = fileUtil;
    }

    public async ValueTask AddFileAtPathToRepoIfNeeded(string filePath, string fileName, string libraryName, string gitRepoUri,
        CancellationToken cancellationToken = default, string? updateDetails = null)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logAdding(_logger, fileName, libraryName, gitRepoUri, null);

        string gitDirectory = await _gitUtil.CloneToTempDirectory(gitRepoUri, cancellationToken: cancellationToken)
                                            .NoSync();

        try
        {
            string resourcesDirectory = GetPathWithin(gitDirectory, Path.Combine("src", libraryName, "Resources"), "Resources directory");
            string targetFilePath = GetPathWithin(resourcesDirectory, fileName, "Target file");

            (bool needToUpdate, string newHash) = await _hashChecker.CheckForHashDifferences(gitDirectory, filePath, _hashFilename, cancellationToken)
                                                                     .NoSync();

            if (!needToUpdate)
                return;

            await _directoryUtil.Create(resourcesDirectory, cancellationToken: cancellationToken).NoSync();

            string gitName = EnvironmentUtil.GetVariableStrict("GIT__NAME");
            string gitEmail = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");
            string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

            await _fileUtil.Copy(filePath, targetFilePath, true, cancellationToken)
                           .NoSync();

            await _hashSaver.SaveHashToGitRepoWithoutClearingResources(gitDirectory, newHash, _hashFilename, gitName, gitEmail, gitHubToken,
                                cancellationToken, updateDetails)
                            .NoSync();
        }
        finally
        {
            await _directoryUtil.DeleteIfExists(gitDirectory, CancellationToken.None).NoSync();
        }
    }

    public async ValueTask PushIfChangesNeeded(string filePath, string fileName, string libraryName, string gitRepoUri, bool ignoreHashing = false,
        CancellationToken cancellationToken = default, string? updateDetails = null)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logPushing(_logger, fileName, libraryName, gitRepoUri, null);

        string gitDirectory = await _gitUtil.CloneToTempDirectory(gitRepoUri, cancellationToken: cancellationToken)
                                            .NoSync();

        try
        {
            string resourcesDirectory = GetPathWithin(gitDirectory, Path.Combine("src", libraryName, "Resources"), "Resources directory");
            string targetFilePath = GetPathWithin(resourcesDirectory, fileName, "Target file");

            (bool needToUpdate, string newHash) = await _hashChecker.CheckForHashDifferences(gitDirectory, filePath, _hashFilename, cancellationToken)
                                                                     .NoSync();

            if (ignoreHashing)
            {
                _logger.LogWarning("Ignoring hash results, continuing...");
            }
            else if (!needToUpdate)
            {
                return;
            }

            string gitName = EnvironmentUtil.GetVariableStrict("GIT__NAME");
            string gitEmail = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");
            string ghUsername = EnvironmentUtil.GetVariableStrict("GH__USERNAME");
            string nuGetToken = EnvironmentUtil.GetVariableStrict("NUGET__TOKEN");
            string version = EnvironmentUtil.GetVariableStrict("BUILD_VERSION");
            string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

            await _packageManager.BuildPackAndPushFile(gitDirectory, libraryName, targetFilePath, filePath, version, nuGetToken, cancellationToken)
                                 .NoSync();

            await _hashSaver.SaveHashToGitRepoAsFile(gitDirectory, libraryName, newHash, fileName, _hashFilename, gitName, gitEmail, ghUsername,
                                gitHubToken, cancellationToken, updateDetails)
                            .NoSync();

            await CreateGitHubRelease(filePath, libraryName, version, ghUsername, cancellationToken)
                .NoSync();

            await PublishToGitHubPackages(gitDirectory, libraryName, version, gitHubToken, cancellationToken)
                .NoSync();
        }
        finally
        {
            await _directoryUtil.DeleteIfExists(gitDirectory, CancellationToken.None).NoSync();
        }
    }

    public async ValueTask PushIfChangesNeededForDirectory(string resourcesRelativeDir, string sourceDir, string libraryName, string gitRepoUri,
        bool ignoreHashing = false, CancellationToken cancellationToken = default, string? updateDetails = null)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logResources(_logger, resourcesRelativeDir, libraryName, gitRepoUri, null);

        string gitDirectory = await _gitUtil.CloneToTempDirectory(gitRepoUri, cancellationToken: cancellationToken)
                                            .NoSync();

        try
        {
            string resourcesDirectory = GetPathWithin(gitDirectory, Path.Combine("src", libraryName, "Resources"), "Resources directory");
            string targetDir = GetPathWithin(resourcesDirectory, resourcesRelativeDir, "Target directory");

            (bool needToUpdate, string newHash) = await _hashChecker.CheckForHashDifferencesOfDirectory(gitDirectory, sourceDir, _hashFilename,
                                                                         cancellationToken)
                                                                     .NoSync();

            if (ignoreHashing)
            {
                _logger.LogWarning("Ignoring hash results, continuing...");
            }
            else if (!needToUpdate)
            {
                return;
            }

            await _directoryUtil.Create(targetDir, cancellationToken: cancellationToken)
                                .NoSync();

            string gitName = EnvironmentUtil.GetVariableStrict("GIT__NAME");
            string gitEmail = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");
            string nuGetToken = EnvironmentUtil.GetVariableStrict("NUGET__TOKEN");
            string version = EnvironmentUtil.GetVariableStrict("BUILD_VERSION");
            string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

            await _packageManager.BuildPackAndPushDirectory(gitDirectory, libraryName, targetDir, sourceDir, version, nuGetToken, cancellationToken)
                                 .NoSync();

            await _hashSaver.SaveHashToGitRepoWithoutClearingResources(gitDirectory, newHash, _hashFilename, gitName, gitEmail, gitHubToken,
                                cancellationToken, updateDetails)
                            .NoSync();

            await PublishToGitHubPackages(gitDirectory, libraryName, version, gitHubToken, cancellationToken)
                .NoSync();
        }
        finally
        {
            await _directoryUtil.DeleteIfExists(gitDirectory, CancellationToken.None).NoSync();
        }
    }

    private ValueTask CreateGitHubRelease(string filePath, string libraryName, string version, string username, CancellationToken cancellationToken)
    {
        return _releasesUtil.Create(username, libraryName.ToLowerInvariantFast(), version, version, "Automated release update", filePath, false, false,
            cancellationToken);
    }

    private async ValueTask PublishToGitHubPackages(string gitDirectory, string libraryName, string version, string gitHubToken,
        CancellationToken cancellationToken)
    {
        string nuGetPackagePath = GetPathWithin(gitDirectory, $"{libraryName}.{version}.nupkg", "NuGet package");

        await _dotnetNuGetUtil.Push(nuGetPackagePath, source: "https://nuget.pkg.github.com/soenneker/index.json", apiKey: gitHubToken,
                                  cancellationToken: cancellationToken)
                              .NoSync();
    }

    private static string GetPathWithin(string rootDirectory, string path, string description)
    {
        string root = Path.GetFullPath(rootDirectory);
        string candidate = Path.GetFullPath(path, root);
        ReadOnlySpan<char> prefix = Path.TrimEndingDirectorySeparator(root.AsSpan());
        if (candidate.Length <= prefix.Length || candidate[prefix.Length] != Path.DirectorySeparatorChar ||
            !candidate.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{description} must be located within {root}.");

        return candidate;
    }
}
