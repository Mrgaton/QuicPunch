using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

return await NativeBuilder.RunAsync(args);

internal static partial class NativeBuilder
{
    private const string WindowsRid = "win-x64";
    private const string LinuxRid = "linux-x64";

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            bool prepareSource = args is ["--prepare-source"];
            bool compileOnly = args is ["--compile-only", ..];
            if (compileOnly) args = args[1..];
            if (args is ["--record-android", var androidRid, var ndk])
            {
                NativeBuildProvenance.RecordAndroid(FindRepositoryRoot(), androidRid, ndk);
                return 0;
            }
            if (args is ["--verify-android", var verifyRid])
            {
                NativeBuildProvenance.VerifyAndroid(FindRepositoryRoot(), verifyRid);
                return 0;
            }
            string rid = ParseRid(prepareSource ? [] : args);
            string repositoryRoot = FindRepositoryRoot();
            BuildLock buildLock = await ReadLockAsync();
            if (buildLock.TlsGroups != "X25519MLKEM768")
                throw new InvalidDataException("A classical TLS group is not allowed in QuicNet v2.");
            // OpenSSL's Windows Perl generator still creates paths that can exceed MAX_PATH.
            // Keep the source/build cache name intentionally short on Windows.
            string artifactsRoot = OperatingSystem.IsWindows()
                ? @"C:\qp_nb"
                : Environment.GetEnvironmentVariable("QUICNET_NATIVE_BUILD_CACHE") ?? Path.Combine(repositoryRoot, ".artifacts", "native-builder");
            string sourceDirectory = Path.Combine(artifactsRoot, $"m{buildLock.MsQuicCommit[..8]}-{buildLock.OpenSslCommit[..8]}-cms");

            ValidateHost(rid);
            Toolchain tools = DiscoverToolchain(rid);
            Directory.CreateDirectory(artifactsRoot);
            // Desktop/Android managed builds can invoke this project concurrently.
            // Serialize checkout, linking and artifact copies in the shared cache.
            await using FileStream buildLease = await AcquireBuildLeaseAsync(Path.Combine(artifactsRoot, "builder.lock"));

            CheckoutSources(tools, buildLock, sourceDirectory);
            RemoveRelocatedBuildCache(sourceDirectory);
            ApplyPqcPatch(tools, sourceDirectory, repositoryRoot);
            ApplyCallbackQueryPatch(tools, sourceDirectory, repositoryRoot);
            ApplyAckFrequencyPatch(tools, sourceDirectory, repositoryRoot);
            string x509Patch = Path.Combine(repositoryRoot,"QuicPunch.NativeBuilder","msquic-openssl4.patch");
            if (!File.ReadAllText(Path.Combine(sourceDirectory,"src","platform","selfsign_openssl.c")).Contains(
                "const X509_NAME *IssuerName = NULL;",StringComparison.Ordinal))
                Run(tools.Git,["-C",sourceDirectory,"apply",x509Patch],null,tools.Path);
            string cmsPatch = Path.Combine(repositoryRoot, "QuicPunch.NativeBuilder", "msquic-cms.patch");
            if (File.ReadAllText(Path.Combine(sourceDirectory, "submodules", "CMakeLists.txt"))
                    .Contains("no-comp no-cms no-ct", StringComparison.Ordinal))
                Run(tools.Git, ["-C", sourceDirectory, "apply", cmsPatch], null, tools.Path);
            string bbrPatch = Path.Combine(repositoryRoot, "QuicPunch.NativeBuilder", "msquic-bbr-implicit.patch");
            if (!File.ReadAllText(Path.Combine(sourceDirectory, "src", "core", "bbr.c"))
                    .Contains("They no longer count against the send window.", StringComparison.Ordinal))
                Run(tools.Git, ["-C", sourceDirectory, "apply", bbrPatch], null, tools.Path);
            string guard = Path.Combine(repositoryRoot,"QuicPunch.NativeBuilder","msquic-migration-guard.patch");
            if (!File.ReadAllText(Path.Combine(sourceDirectory,"src","core","connection.c")).Contains(
                "QuicPathGetActive(&Connection->Paths)->DestCid->CID.Length == 0 ||",StringComparison.Ordinal))
                Run(tools.Git,["-C",sourceDirectory,"apply",guard],null,tools.Path);
            string mask = Path.Combine(repositoryRoot,"QuicPunch.NativeBuilder","msquic-mask.patch");
            if (!File.ReadAllText(Path.Combine(sourceDirectory,"src","core","library.c")).Contains(
                "QUICNET_PARAM_GLOBAL_MASK_VERSION",StringComparison.Ordinal))
                Run(tools.Git,["-C",sourceDirectory,"apply",mask],null,tools.Path);
            VerifyPinnedOpenSsl(sourceDirectory, buildLock.OpenSslVersion);
            string opusSource = await PrepareOpusAsync(buildLock, artifactsRoot);
            if (prepareSource)
            {
                Console.WriteLine($"MSQUIC_SOURCE={sourceDirectory}");
                Console.WriteLine($"OPUS_SOURCE={opusSource}");
                return 0;
            }
            BuildMsQuic(tools, sourceDirectory, rid);
            if (!compileOnly) BuildOpenSslCli(tools, sourceDirectory, rid);

            string builtLibrary = FindBuiltLibrary(sourceDirectory, rid);
            if (!compileOnly)
            {
                VerifyNativeDependencies(tools, builtLibrary, rid);
                VerifyOpenSslCapabilities(tools, sourceDirectory, buildLock.TlsGroups, rid);
            }
            string bridge = BuildTransportBridge(tools, repositoryRoot, sourceDirectory, opusSource, rid);
            if (IsLinuxRid(rid)) VerifyLinuxLibrary(tools, bridge, rid, "qp_");
            if (compileOnly)
            {
                // Never install unverified artifacts or write a provenance stamp.
                Console.WriteLine($"Staged native build in {Path.GetDirectoryName(bridge)}");
                return 0;
            }
            string destinationDirectory = Path.Combine(repositoryRoot, "QuicPunch", "runtimes", rid, "native");
            Directory.CreateDirectory(destinationDirectory);
            string destination = CopyIfChanged(builtLibrary, destinationDirectory, out string hash);
            CopyIfChanged(bridge, destinationDirectory, out string bridgeHash);
            NativeBuildProvenance.RecordDesktop(repositoryRoot, rid, destinationDirectory,
                Run(tools.CMake, ["--version"], repositoryRoot, tools.Path, captureOutput: true).Split('\n')[0].Trim(),
                Path.GetFileName(builtLibrary), Path.GetFileName(bridge));

            string verification = Path.Combine(repositoryRoot, "QuicPunch", "obj", "native", rid, "verified.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(verification)!);
            await File.WriteAllLinesAsync(verification, [hash, bridgeHash]);
            Console.WriteLine($"Built and verified {destination}");
            Console.WriteLine($"SHA256: {hash}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static async Task<FileStream> AcquireBuildLeaseAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        bool announced = false;
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                if (!announced) { Console.WriteLine("Waiting for the other native build to release the shared cache..."); announced = true; }
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    private static string BuildTransportBridge(Toolchain tools, string root, string source, string opus, string rid)
    {
        string openssl = Path.Combine(OpenSslBuildDirectory(source, rid), "openssl");
        if (rid == WindowsRid) openssl = Path.Combine(openssl, "release");
        string output = Path.Combine(root, "QuicPunch.NativeBuilder", "obj", "bridge", rid);
        string library = FindBuiltLibrary(source, rid);
        if (rid == WindowsRid) library = Path.ChangeExtension(library, ".lib");
        var arguments = new List<string> { "-S", Path.Combine(root, "QuicPunch.AndroidProbe", "native"), "-B", output,
            "-DMSQUIC_ROOT=" + source, "-DMSQUIC_LIBRARY=" + library, "-DOPENSSL_ROOT=" + openssl, "-DOPUS_ROOT=" + opus };
        if (rid == WindowsRid) arguments.AddRange(["-A", "x64"]);
        arguments.AddRange(BridgeToolchain(rid));
        Run(tools.CMake, arguments, root, tools.Path);
        Run(tools.CMake, ["--build", output, "--config", "Release", "--parallel"], root, tools.Path);
        string name = rid == WindowsRid ? "qp_transport.dll" : "libqp_transport.so";
        return Path.Combine(output, rid == WindowsRid ? "Release" : "", name);
    }

    private static string ParseRid(string[] args)
    {
        if (args.Length == 0)
            return OperatingSystem.IsWindows() ? WindowsRid :
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? LinuxArmRid : LinuxRid;

        if (args.Length == 2 && args[0] == "--rid" && args[1] is WindowsRid or LinuxRid or LinuxArmRid)
            return args[1];

        throw new ArgumentException("Usage: dotnet run --project QuicPunch.NativeBuilder -- [--rid win-x64|linux-x64|linux-arm64 | --prepare-source]");
    }

    private static void ValidateHost(string rid)
    {
        bool matchesHost = rid == WindowsRid && OperatingSystem.IsWindows() ||
                           IsLinuxRid(rid) && OperatingSystem.IsLinux();
        if (!matchesHost)
            throw new PlatformNotSupportedException(
                $"RID '{rid}' must be built on its matching operating system. Use the matrix CI build to produce both artifacts.");

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 &&
            (rid != LinuxArmRid || RuntimeInformation.ProcessArchitecture != Architecture.Arm64))
            throw new PlatformNotSupportedException("The native builder supports x64 hosts, and ARM64 hosts for linux-arm64 only.");
    }

    private static async Task<BuildLock> ReadLockAsync()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "native-build.lock.json");
        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<BuildLock>(stream, JsonOptions) ??
               throw new InvalidDataException($"Could not read {path}.");
    }

    private static Toolchain DiscoverToolchain(string rid)
    {
        var additionalPaths = new List<string>();
        if (rid == WindowsRid)
        {
            AddIfDirectory(additionalPaths, @"C:\Program Files\CMake\bin");
            string vsPath = "";
            try { vsPath = FindVisualStudio(); } catch { }
            if (!string.IsNullOrEmpty(vsPath))
            {
                AddIfDirectory(additionalPaths, Path.Combine(vsPath, @"Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin"));
            }
            AddIfDirectory(additionalPaths, @"C:\Strawberry\perl\bin");
            AddIfDirectory(additionalPaths, @"C:\Strawberry\c\bin");
            AddIfDirectory(additionalPaths, @"C:\xampp\perl\bin");
            AddIfDirectory(additionalPaths, @"C:\Program Files\NASM");
            AddIfDirectory(additionalPaths, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "bin", "NASM"));
        }

        string path = string.Join(Path.PathSeparator, additionalPaths.Append(Environment.GetEnvironmentVariable("PATH") ?? ""));
        string shell = FindTool("pwsh", path);
        string git = FindTool("git", path);
        string cmake = FindTool("cmake", path);
        _ = FindTool("perl", path);
        _ = FindTool("nasm", path);

        if (rid == WindowsRid)
            _ = FindVisualStudio();
        else
        {
            if (IsCross(rid)) _ = FindTool(ArmTriplet + "-gcc", path);
            else _ = FindAnyTool(["clang", "gcc"], path);
            _ = FindTool("make", path);
        }

        return new Toolchain(shell, git, cmake, path);
    }

    private static void CheckoutSources(Toolchain tools, BuildLock buildLock, string sourceDirectory)
    {
        if (!Directory.Exists(Path.Combine(sourceDirectory, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sourceDirectory)!);
            Run(tools.Git, ["clone", "--filter=blob:none", "--no-checkout", buildLock.MsQuicRepository, sourceDirectory], null, tools.Path);
        }

        Run(tools.Git, ["-C", sourceDirectory, "fetch", "--depth", "1", "origin", buildLock.MsQuicCommit], null, tools.Path);
        Run(tools.Git, ["-C", sourceDirectory, "checkout", "--detach", buildLock.MsQuicCommit], null, tools.Path);
        // Keep the TLS dependency on its separately pinned production revision.
        // The OpenSSL test submodules aren't inputs to the static library.
        Run(tools.Git, ["-C", sourceDirectory, "submodule", "update", "--init", "--depth", "1", "--",
            "submodules/clog"], null, tools.Path);
        if (OperatingSystem.IsWindows())
            Run(tools.Git, ["-C", sourceDirectory, "submodule", "update", "--init", "--depth", "1", "--",
                "submodules/xdp-for-windows"], null, tools.Path);
        string openSslDirectory = Path.Combine(sourceDirectory, "submodules", "openssl");
        string gitMetadata = Path.Combine(openSslDirectory, ".git");
        if (!Directory.Exists(gitMetadata) && !File.Exists(gitMetadata))
            Run(tools.Git, ["clone", "--filter=blob:none", "--no-checkout", buildLock.OpenSslRepository, openSslDirectory], null, tools.Path);
        Run(tools.Git, ["-C", openSslDirectory, "fetch", "--depth", "1", "origin", buildLock.OpenSslCommit], null, tools.Path);
        Run(tools.Git, ["-C", openSslDirectory, "checkout", "--detach", buildLock.OpenSslCommit], null, tools.Path);
    }

    /// <summary>
    /// The official release archive, not the git tree: it is the one that carries the neural models. Every build checks the
    /// archive against the pinned hash and extracts it again, so an altered cache cannot reach the bridge.
    /// </summary>
    private static async Task<string> PrepareOpusAsync(BuildLock buildLock, string artifactsRoot)
    {
        string name = $"opus-{buildLock.OpusVersion}";
        string archive = Path.Combine(artifactsRoot, name + ".tar.gz");
        if (!File.Exists(archive) || HashFile(archive) != buildLock.OpusSha256)
        {
            Console.WriteLine($"Downloading {buildLock.OpusUrl}");
            string pending = archive + ".tmp";
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            await using (var output = File.Create(pending))
            await using (var input = await http.GetStreamAsync(buildLock.OpusUrl))
                await input.CopyToAsync(output);
            string actual = HashFile(pending);
            if (actual != buildLock.OpusSha256)
            {
                File.Delete(pending);
                throw new InvalidDataException($"The Opus {buildLock.OpusVersion} archive has SHA-256 {actual} instead of the pinned one.");
            }
            File.Move(pending, archive, overwrite: true);
        }
        // Extracting keeps the dates of the archive, so CMake does not rebuild unchanged sources.
        await using var compressed = File.OpenRead(archive);
        await using var tar = new GZipStream(compressed, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(tar, artifactsRoot, overwriteFiles: true);
        string source = Path.Combine(artifactsRoot, name);
        Console.WriteLine($"Opus source version: {buildLock.OpusVersion}");
        return source;
    }

    private static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void ApplyPqcPatch(Toolchain tools, string sourceDirectory, string repositoryRoot)
    {
        string tlsSource = Path.Combine(sourceDirectory, "src", "platform", "tls_openssl.c");
        string source = File.ReadAllText(tlsSource);
        if (source.Contains("SSL_set1_groups_list(TlsContext->Ssl, \"X25519MLKEM768\")", StringComparison.Ordinal) &&
            source.Contains("SSL_set1_sigalgs_list(TlsContext->Ssl, \"mldsa65\")", StringComparison.Ordinal) &&
            source.Contains("SSL_get0_group_name", StringComparison.Ordinal))
            return;

        string patch = Path.Combine(repositoryRoot, "QuicPunch.NativeBuilder", "msquic-openssl-pqc.patch");
        Run(tools.Git, ["-C", sourceDirectory, "apply", "--check", patch], null, tools.Path);
        Run(tools.Git, ["-C", sourceDirectory, "apply", patch], null, tools.Path);
    }

    private static void ApplyCallbackQueryPatch(Toolchain tools, string sourceDirectory, string repositoryRoot)
    {
        string source = File.ReadAllText(Path.Combine(sourceDirectory, "src", "core", "connection.c"));
        if (source.Contains("QUICNET_PARAM_CONN_CALLBACK_HANDLER", StringComparison.Ordinal)) return;
        string patch = Path.Combine(repositoryRoot, "QuicPunch.NativeBuilder", "msquic-callback-query.patch");
        Run(tools.Git, ["-C", sourceDirectory, "apply", "--check", patch], null, tools.Path);
        Run(tools.Git, ["-C", sourceDirectory, "apply", patch], null, tools.Path);
    }

    private static void ApplyAckFrequencyPatch(Toolchain tools, string sourceDirectory, string repositoryRoot)
    {
        string source = File.ReadAllText(Path.Combine(sourceDirectory, "src", "core", "send.c"));
        if (source.Contains("ACK_FREQUENCY must respect the receiver", StringComparison.Ordinal)) return;
        string patch = Path.Combine(repositoryRoot, "QuicPunch.NativeBuilder", "msquic-ack-frequency.patch");
        Run(tools.Git, ["-C", sourceDirectory, "apply", "--check", patch], null, tools.Path);
        Run(tools.Git, ["-C", sourceDirectory, "apply", patch], null, tools.Path);
    }

    private static void RemoveRelocatedBuildCache(string sourceDirectory)
    {
        string buildDirectory = Path.Combine(sourceDirectory, "build");
        string? cache = Directory.Exists(buildDirectory)
            ? Directory.EnumerateFiles(buildDirectory, "CMakeCache.txt", SearchOption.AllDirectories).FirstOrDefault()
            : null;
        if (cache == null)
            return;

        string normalizedSource = sourceDirectory.Replace('\\', '/');
        string contents = File.ReadAllText(cache).Replace('\\', '/');
        if (contents.Contains(normalizedSource, StringComparison.OrdinalIgnoreCase))
            return;

        Console.WriteLine($"Removing relocated CMake cache: {buildDirectory}");
        Directory.Delete(buildDirectory, recursive: true);
    }

    private static void VerifyPinnedOpenSsl(string sourceDirectory, string expectedVersion)
    {
        string versionFile = Path.Combine(sourceDirectory, "submodules", "openssl", "VERSION.dat");
        string text = File.ReadAllText(versionFile);
        int major = ReadVersionPart(text, "MAJOR");
        int minor = ReadVersionPart(text, "MINOR");
        int patch = ReadVersionPart(text, "PATCH");
        Version actual = new(major, minor, patch);
        if (actual != Version.Parse(expectedVersion) || !Regex.IsMatch(text, @"(?m)^PRE_RELEASE_TAG=\r?$"))
            throw new InvalidDataException($"Expected the final OpenSSL {expectedVersion}, but the source reports {actual} or a prerelease.");

        Console.WriteLine($"MsQuic OpenSSL submodule version: {actual}");
    }

    private static void BuildMsQuic(Toolchain tools, string sourceDirectory, string rid)
    {
        var arguments = new List<string>();
        if (rid == WindowsRid)
        {
            string developmentShell = Path.Combine(FindVisualStudio(), "Common7", "Tools", "Launch-VsDevShell.ps1");
            string generator = DetectVisualStudioGenerator();
            string command = $"& '{developmentShell}' -Arch amd64 -HostArch amd64; " +
                             $"& '{Path.Combine(sourceDirectory, "scripts", "build.ps1")}' " +
                             $"-Config Release -Arch x64 -Platform windows -Tls openssl " +
                             $"-DisableTest -DisableTools -DisablePerf -Generator '{generator}' -Parallel 0; " +
                             "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
            arguments.AddRange(["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command]);
        }
        else
        {
            arguments.Add(Path.Combine(sourceDirectory, "scripts", "build.ps1"));
            arguments.AddRange(["-Config", "Release", "-Tls", "openssl", "-DisableTest", "-DisableTools", "-DisablePerf", "-Parallel", "0"]);
            AddLinuxTarget(arguments, sourceDirectory, rid);
        }

        Run(tools.Shell, arguments, sourceDirectory, tools.Path);
    }

    private static string FindBuiltLibrary(string sourceDirectory, string rid)
    {
        string fileName = rid == WindowsRid ? "msquic.dll" : "libmsquic.so";
        string expected = Path.Combine(sourceDirectory, "artifacts", "bin", PlatformOf(rid), ArchitectureOf(rid) + "_Release_openssl", fileName);
        if (!File.Exists(expected))
            throw new FileNotFoundException("MsQuic did not produce the expected native library.", expected);
        return expected;
    }

    private static void BuildOpenSslCli(Toolchain tools, string sourceDirectory, string rid)
    {
        string buildDirectory = Path.Combine(OpenSslBuildDirectory(sourceDirectory, rid), "submodules", "openssl");
        if (rid == WindowsRid) buildDirectory = Path.Combine(buildDirectory, "release");
        if (!Directory.Exists(buildDirectory))
            throw new DirectoryNotFoundException($"The expected OpenSSL build directory was not produced: {buildDirectory}");

        if (rid == WindowsRid)
        {
            string developmentShell = Path.Combine(FindVisualStudio(), "Common7", "Tools", "Launch-VsDevShell.ps1");
            string command = $"& '{developmentShell}' -Arch amd64 -HostArch amd64; " +
                             $"Set-Location '{buildDirectory}'; nmake /NOLOGO apps\\openssl.exe; " +
                             "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
            Run(tools.Shell, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command], sourceDirectory, tools.Path);
        }
        else
        {
            string make = FindTool("make", tools.Path);
            Run(make, ["-C", buildDirectory, "apps/openssl"], sourceDirectory, tools.Path);
        }
    }

    private static void VerifyNativeDependencies(Toolchain tools, string library, string rid)
    {
        if (IsLinuxRid(rid))
        {
            VerifyLinuxLibrary(tools, library, rid, "MsQuic");
            return;
        }

        byte[] image = File.ReadAllBytes(library);
        string printable = System.Text.Encoding.ASCII.GetString(image);
        if (DependencyRegex().IsMatch(printable))
            throw new InvalidDataException("MsQuic unexpectedly references a dynamic OpenSSL library.");
    }

    private static void VerifyOpenSslCapabilities(Toolchain tools, string sourceDirectory, string expectedGroups, string rid)
    {
        string executableName = OperatingSystem.IsWindows() ? "openssl.exe" : "openssl";
        string buildRoot = Path.Combine(sourceDirectory, "build");
        string? executable = OperatingSystem.IsLinux() ? Path.Combine(OpenSslBuildDirectory(sourceDirectory, rid), "submodules", "openssl", "apps", "openssl") :
            Directory.EnumerateFiles(buildRoot, executableName, SearchOption.AllDirectories)
            .FirstOrDefault(path => path.Contains($"{Path.DirectorySeparatorChar}apps{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        if (executable == null)
            throw new FileNotFoundException("The OpenSSL command-line executable was not produced, so PQC capabilities cannot be verified.");

        // An ARM64 program runs on x64 through the binfmt entry of qemu-user.
        string version = Run(executable, ["version", "-a"], null, tools.Path, captureOutput: true);
        if (IsLinuxRid(rid) && !version.Contains(rid == LinuxArmRid ? "platform: linux-aarch64" : "platform: linux-x86_64", StringComparison.Ordinal))
            throw new InvalidDataException($"OpenSSL was not configured for {rid}: {version}");
        string kems = Run(executable, ["list", "-kem-algorithms"], null, tools.Path, captureOutput: true);
        string groups = Run(executable, ["list", "-tls1_3", "-tls-groups"], null, tools.Path, captureOutput: true);
        string signatures = Run(executable, ["list", "-signature-algorithms"], null, tools.Path, captureOutput: true);
        if (!signatures.Contains("ML-DSA-65", StringComparison.OrdinalIgnoreCase) ||
            !kems.Contains("ML-KEM-768", StringComparison.OrdinalIgnoreCase) ||
            !groups.Contains(expectedGroups, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The built OpenSSL does not expose ML-DSA-65, ML-KEM-768 and X25519MLKEM768.");

        Console.WriteLine(version.Trim());
        Console.WriteLine($"Verified ML-KEM-768 and TLS groups {expectedGroups}.");
    }

    private static string CopyIfChanged(string source, string destinationDirectory, out string hash)
    {
        string destination = Path.Combine(destinationDirectory, Path.GetFileName(source));
        using var artifact = File.OpenRead(source);
        hash = Convert.ToHexString(SHA256.HashData(artifact));
        if (File.Exists(destination))
        {
            using var existing = File.OpenRead(destination);
            if (Convert.ToHexString(SHA256.HashData(existing)) == hash)
                return destination;
        }

        // An interrupted copy must not leave a native library that looks ready to package.
        string pending = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, pending);
            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
        return destination;
    }

    private static string Run(
        string executable,
        IEnumerable<string> arguments,
        string? workingDirectory,
        string path,
        bool captureOutput = false)
    {
        using var process = new Process();
        process.StartInfo.FileName = executable;
        process.StartInfo.WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = captureOutput;
        process.StartInfo.RedirectStandardError = captureOutput;
        process.StartInfo.Environment["PATH"] = path;
        foreach (string argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        Console.WriteLine($"> {Path.GetFileName(executable)} {string.Join(' ', process.StartInfo.ArgumentList)}");
        process.Start();
        string stdout = captureOutput ? process.StandardOutput.ReadToEnd() : "";
        string stderr = captureOutput ? process.StandardError.ReadToEnd() : "";
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Command failed with exit code {process.ExitCode}: {executable}{Environment.NewLine}{stdout}{stderr}");
        return stdout + stderr;
    }

    private static string FindTool(string name, string path)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        foreach (string extension in extensions)
        {
            string candidate = Path.Combine(directory.Trim('"'), name + extension);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException(
            $"Required native build tool '{name}' was not found. See doc/core/post-quantum-msquic.md for the host toolchain requirement.");
    }

    private static string FindAnyTool(IEnumerable<string> names, string path)
    {
        foreach (string name in names)
        {
            try { return FindTool(name, path); }
            catch (FileNotFoundException) { }
        }
        throw new FileNotFoundException($"None of the required tools were found: {string.Join(", ", names)}.");
    }

    private static string FindVisualStudio()
    {
        string vsWhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vsWhere))
            throw new FileNotFoundException("Visual Studio C++ Build Tools and the Windows SDK are required.", vsWhere);

        string installation = Run(vsWhere,
            ["-latest", "-prerelease", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath"],
            null, Environment.GetEnvironmentVariable("PATH") ?? "", captureOutput: true).Trim();
        return string.IsNullOrWhiteSpace(installation)
            ? throw new InvalidOperationException("Visual Studio C++ Build Tools were not found.")
            : installation;
    }

    private static string DetectVisualStudioGenerator()
    {
        string version = Run(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe"),
            ["-latest", "-prerelease", "-products", "*", "-property", "installationVersion"], null,
            Environment.GetEnvironmentVariable("PATH") ?? "", captureOutput: true).Trim();
        return Version.Parse(version).Major switch
        {
            17 => "Visual Studio 17 2022",
            18 => "Visual Studio 18 2026",
            int major => throw new PlatformNotSupportedException($"Unsupported Visual Studio major version: {major}.")
        };
    }

    private static int ReadVersionPart(string contents, string name)
    {
        Match match = Regex.Match(contents, $@"(?m)^{name}=(\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value) : throw new InvalidDataException($"Missing {name} in OpenSSL VERSION.dat.");
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "QuicPunch.slnx")) &&
                Directory.Exists(Path.Combine(directory.FullName, "QuicPunch")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate the QuicPunch repository root.");
    }

    private static void AddIfDirectory(ICollection<string> paths, string path)
    {
        if (Directory.Exists(path))
            paths.Add(path);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"(?i)(libssl|libcrypto)(?:[-_.][^\x00\s]*)?\.(?:dll|so)")]
    private static partial Regex DependencyRegex();

    private sealed record Toolchain(string Shell, string Git, string CMake, string Path);

    private sealed record BuildLock(
        string MsQuicRepository,
        string MsQuicCommit,
        string OpenSslRepository,
        string OpenSslCommit,
        string OpenSslVersion,
        string OpusUrl,
        string OpusVersion,
        string OpusSha256,
        string TlsGroups);
}
