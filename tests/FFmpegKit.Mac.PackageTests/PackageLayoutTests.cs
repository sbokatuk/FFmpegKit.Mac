using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace FFmpegKit.Mac.PackageTests;

/// <summary>
/// Asserts the shape of the produced NuGet packages. These run against the packed .nupkg rather
/// than the build output, so they catch packaging regressions the compiler cannot see.
/// </summary>
public class PackageLayoutTests
{
    /// <summary>
    /// The heavyweight payload checks decompress tens of megabytes, and the payload is identical
    /// across target frameworks, so they run against one rather than all three. That the others
    /// carry the same bytes is asserted separately and cheaply by
    /// <see cref="Native_payload_is_identical_across_target_frameworks"/>.
    /// </summary>
    private const string PayloadTargetFramework = "net8.0-macos14.0";

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_carries_a_binding_assembly_for_every_target_framework(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        foreach (var tfm in Packages.ExpectedTargetFrameworks)
        {
            var expected = $"lib/{tfm}/{Packages.AssemblyName(variant)}.dll";
            Assert.True(
                package.GetEntry(expected) is not null,
                $"{Packages.PackageId(variant)} is missing '{expected}'.");
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_carries_the_native_payload_for_every_target_framework(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        foreach (var tfm in Packages.ExpectedTargetFrameworks)
        {
            var entry = package.GetEntry(Packages.ResourcesEntry(variant, tfm));

            // The payload must be a single .resources.zip rather than a .resources directory.
            // The SDK emits the directory form unless CompressBindingResourcePackage is set,
            // which puts ~1000 files at paths long enough to break restore on Windows.
            Assert.True(
                entry is not null,
                $"{Packages.PackageId(variant)} is missing '{Packages.ResourcesEntry(variant, tfm)}'. " +
                "Has CompressBindingResourcePackage been unset?");

            // The native payload is tens of megabytes; anything tiny means an empty placeholder.
            Assert.True(entry!.Length > 10_000_000, $"'{entry.FullName}' is only {entry.Length} bytes.");
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Native_payload_is_the_same_across_target_frameworks(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        // net8/net9 are packed by the .NET 9 SDK and net10 by the .NET 10 one, and
        // merge-packages.py then grafts the net10 lib/ tree into the other package. Nothing in
        // that flow guarantees the two passes bound the same variant or the same native version,
        // so this is where a mismatched graft would be caught.
        //
        // Compared by logical content, not bytes: each pass re-zips the payload and the archives
        // embed their own timestamps, so the same frameworks legitimately produce different CRCs.
        // The SDK-generated 'manifest' entry is excluded too - each TFM's macOS SDK writes its
        // own schema (net9 added IdentityWithoutPathSeparatorSuffix and
        // LinkWithSwiftSystemLibraries elements), so it legitimately differs while the actual
        // native frameworks must not.
        var manifests = new List<(string Tfm, List<(string Name, long Length)> Entries)>();

        foreach (var tfm in Packages.ExpectedTargetFrameworks)
        {
            // Opened and released one at a time - three FullGpl payloads at once would be ~130 MB.
            using var payload = Packages.OpenNativePayload(package, variant, tfm);
            manifests.Add((tfm, payload.Entries
                .Where(e => e.FullName != "manifest")
                .Select(e => (e.FullName, e.Length))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .ToList()));
        }

        var reference = manifests[0];
        foreach (var (tfm, entries) in manifests.Skip(1))
        {
            Assert.True(
                reference.Entries.SequenceEqual(entries),
                $"The native payload for {tfm} differs from {reference.Tfm} in {Packages.PackageId(variant)}.");
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Native_payload_carries_every_xcframework(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);

        var present = payload.Entries
            .Select(e => e.FullName.Split('/')[0])
            .Where(name => name.EndsWith(".xcframework", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var expected = Packages.ExpectedXcFrameworks
            .Select(name => $"{name}.xcframework")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, present);
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Native_payload_carries_macos_slices_only(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);

        foreach (var framework in Packages.ExpectedXcFrameworks)
        {
            var slices = SlicesOf(payload, framework);

            // Exactly one macOS slice, and nothing else. An iOS slice creeping back in would inflate
            // the package by ~40% - and FullGpl is ~130 MB of nuget.org's 262,144,000-byte limit.
            // Checked by shape rather than by name, because upstream renames slices between
            // rebuilds.
            Assert.All(slices, slice => Assert.True(
                Packages.IsMacSlice(slice),
                $"{framework}.xcframework carries a non-macOS slice '{slice}'."));

            Assert.Single(slices);
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Xcframework_manifests_match_the_slices_actually_shipped(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);

        foreach (var framework in Packages.ExpectedXcFrameworks)
        {
            var manifest = payload.GetEntry($"{framework}.xcframework/Info.plist");
            Assert.True(manifest is not null, $"{framework}.xcframework has no Info.plist.");

            using var reader = new StreamReader(manifest!.Open());
            var text = reader.ReadToEnd();

            // Stripping the iOS slices means rewriting AvailableLibraries to match. If a
            // directory is gone but the manifest still advertises it, the SDK rejects the
            // whole xcframework - a failure that would only surface in a consuming app's build.
            Assert.DoesNotContain("ios-", text, StringComparison.OrdinalIgnoreCase);

            // Every slice present on disk must be advertised, whatever upstream named it.
            foreach (var slice in SlicesOf(payload, framework))
            {
                Assert.Contains(slice, text, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Native_payload_carries_no_debug_symbols(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);

        // From 8.1.3 upstream ships a dSYMs/ directory in every slice, advertised through
        // DebugSymbolsPath. FetchXcFrameworks.sh strips both: they are ~13 MB per target framework
        // in FullGpl, and the macOS SDK never reads DebugSymbolsPath, so a consuming app gains
        // nothing from them.
        var symbols = payload.Entries
            .Select(e => e.FullName)
            .Where(name => name.Split('/').Any(part =>
                part == "dSYMs" || part.EndsWith(".dSYM", StringComparison.Ordinal)))
            .Take(3)
            .ToList();

        Assert.True(
            symbols.Count == 0,
            $"{Packages.PackageId(variant)} carries debug symbols, e.g. {string.Join(", ", symbols)}.");

        foreach (var framework in Packages.ExpectedXcFrameworks)
        {
            var manifest = payload.GetEntry($"{framework}.xcframework/Info.plist");
            Assert.True(manifest is not null, $"{framework}.xcframework has no Info.plist.");

            using var reader = new StreamReader(manifest!.Open());

            // A manifest still pointing at the stripped directory is a malformed xcframework.
            Assert.DoesNotContain("DebugSymbolsPath", reader.ReadToEnd(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Gpl_variants_ship_the_gpl_only_codecs_and_the_others_do_not(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);

        // Every variant ships identically named xcframeworks, so - unlike the Android packages,
        // where the .aar file name carries the variant - nothing in the layout proves which build
        // is inside. This does: x264 is the GPL encoder that makes the -gpl variants GPL in the
        // first place, so its presence is exactly what the package's licence expression claims.
        // Packing a GPL build under an LGPL licence expression is the one packaging mistake here
        // with legal consequences for consumers, and it is otherwise invisible.
        var macSlice = SlicesOf(payload, "libavcodec").Single();

        // The macOS slice uses the versioned bundle layout: libavcodec.framework/libavcodec is a
        // symlink - stored in the zip as a few bytes of link-target text - and the actual binary
        // is under Versions/A/. Read the largest entry named libavcodec so the real Mach-O is
        // scanned whichever way the zip represents the links.
        var binaryEntry = payload.Entries
            .Where(e => e.FullName.StartsWith($"libavcodec.xcframework/{macSlice}/", StringComparison.Ordinal))
            .Where(e => e.FullName.EndsWith("/libavcodec", StringComparison.Ordinal))
            .OrderByDescending(e => e.Length)
            .First();

        using var libavcodec = binaryEntry.Open();

        var containsX264 = ContainsAscii(libavcodec, "libx264");

        if (Packages.IsGpl(variant))
        {
            Assert.True(containsX264, $"{Packages.PackageId(variant)} declares GPL but has no x264 - is it really a -gpl build?");
        }
        else
        {
            Assert.False(containsX264, $"{Packages.PackageId(variant)} declares LGPL but contains x264 - a GPL build has been packed under an LGPL licence.");
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_declares_the_expected_nuspec_metadata(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        var nuspec = Packages.ReadNuspec(package, variant);

        string Value(string name) => nuspec.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? string.Empty;

        Assert.Equal(Packages.PackageId(variant), Value("id"));
        Assert.NotEmpty(Value("version"));
        Assert.Equal(Packages.LicenseExpression(variant), Value("license"));
        Assert.Equal("icon.png", Value("icon"));
        Assert.Equal("README.md", Value("readme"));
        Assert.Contains("FFmpegKit", Value("description"), StringComparison.Ordinal);

        var dependencyGroups = nuspec.Descendants()
            .Where(e => e.Name.LocalName == "group")
            .Select(e => e.Attribute("targetFramework")?.Value)
            .ToList();

        Assert.Equal(Packages.ExpectedTargetFrameworks.OrderBy(t => t), dependencyGroups.OrderBy(t => t));
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_ships_the_icon_and_readme_it_references(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        Assert.True(package.GetEntry("icon.png") is not null, "icon.png is referenced but not packed.");
        Assert.True(package.GetEntry("README.md") is not null, "README.md is referenced but not packed.");
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_ships_the_registrar_workaround_targets(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        // Without this, untrimmed Release consumers can crash at runtime with the managed-static
        // registrar's missing __Registrar__ type - see FFmpegKit.Net.Mac.targets.
        var id = Packages.PackageId(variant);
        foreach (var folder in new[] { "build", "buildTransitive" })
        {
            var entry = package.GetEntry($"{folder}/{id}.targets");
            Assert.True(entry is not null, $"{folder}/{id}.targets is not packed.");

            using var stream = entry!.Open();
            var project = System.Xml.Linq.XDocument.Load(stream).Root!;
            var ns = project.Name.Namespace;

            // Not at evaluation: an unconditional default there forced partial-static onto apps
            // that trim, which then fail to link against the SDK's precompiled registrar
            // (undefined _OBJC_CLASS_$_CIFilter) - every Release build of a `dotnet new macos` app.
            var evaluationTime = project.Elements(ns + "PropertyGroup").SelectMany(group => group.Elements(ns + "Registrar"));
            Assert.True(!evaluationTime.Any(), $"{folder}/{id}.targets sets Registrar at evaluation time.");

            // In a target that runs once the SDK knows how much the app trims, right before either
            // SDK generation reads the registrar, and only when the app has not chosen one.
            var target = project.Elements(ns + "Target").SingleOrDefault(t =>
                t.Descendants(ns + "Registrar").Any(r => r.Value.Trim() == "partial-static"));
            Assert.True(target is not null, $"{folder}/{id}.targets has no target that defaults Registrar to partial-static.");

            var beforeTargets = ((string?)target!.Attribute("BeforeTargets") ?? string.Empty).Split(';', StringSplitOptions.TrimEntries);
            Assert.Contains("SelectRegistrar", beforeTargets);
            Assert.Contains("_ComputeLinkerFeatures", beforeTargets);
            Assert.Contains("_ComputeLinkMode", (string?)target.Attribute("DependsOnTargets") ?? string.Empty, StringComparison.Ordinal);
            var condition = (string?)target.Attribute("Condition") ?? string.Empty;
            Assert.Contains("'$(Registrar)' == ''", condition, StringComparison.Ordinal);
            // NativeAOT accepts only managed-static, so the package must not choose there.
            Assert.Contains("'$(_UseNativeAot)' != 'true'", condition, StringComparison.Ordinal);

            // partial-static only for apps that trim nothing; static only for partly trimmed
            // Release builds; nothing else, so fully trimmed apps keep the SDK's own registrar.
            var registrars = target.Descendants(ns + "Registrar")
                .ToDictionary(r => r.Value.Trim(), r => (string?)r.Attribute("Condition") ?? string.Empty);
            Assert.Equal(new[] { "partial-static", "static" }, registrars.Keys.Order(StringComparer.Ordinal));
            Assert.Contains("'$(_FFmpegKitNetMacAnyTrimmed)' != 'true'", registrars["partial-static"], StringComparison.Ordinal);
            Assert.Contains("'$(_FFmpegKitNetMacTrimMode)' != 'full'", registrars["static"], StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_warns_apps_below_the_frameworks_minimum_macos_version(string variant)
    {
        using var package = Packages.OpenPackage(variant);
        var id = Packages.PackageId(variant);

        // The FFMPEGKIT001 check comes in through a generated .props that imports it, packed beside
        // the registrar .targets in both folders - see FFmpegKit.Net.Mac.MinimumOSVersion.targets.
        string? reference = null;
        foreach (var folder in new[] { "build", "buildTransitive" })
        {
            var check = ReadText(package, $"{folder}/FFmpegKit.Net.Mac.MinimumOSVersion.targets");
            Assert.Contains("FFMPEGKIT001", check, StringComparison.Ordinal);
            Assert.Contains("_FFmpegKitNetMacMinimumOSVersion", check, StringComparison.Ordinal);

            var props = ReadText(package, $"{folder}/{id}.props");
            Assert.Contains("FFmpegKit.Net.Mac.MinimumOSVersion.targets", props, StringComparison.Ordinal);

            var declared = Regex.Match(
                props,
                "<_FFmpegKitNetMacMinimumOSVersion>([^<]+)</_FFmpegKitNetMacMinimumOSVersion>");
            Assert.True(declared.Success, $"{folder}/{id}.props does not set _FFmpegKitNetMacMinimumOSVersion.");

            reference ??= declared.Groups[1].Value;
            Assert.Equal(reference, declared.Groups[1].Value);
        }

        // The value is read from the frameworks at pack time, so it must be exactly the highest
        // LSMinimumSystemVersion the payload's frameworks declare - lower would let apps through
        // that the frameworks do not support, higher would warn apps that are fine. The versioned
        // bundle layout keeps each framework's real Info.plist under Versions/<x>/Resources/.
        using var payload = Packages.OpenNativePayload(package, variant, PayloadTargetFramework);
        var declaredByFrameworks = payload.Entries
            .Where(e => e.FullName.Contains(".framework/", StringComparison.Ordinal))
            .Where(e => e.FullName.EndsWith("/Resources/Info.plist", StringComparison.Ordinal))
            .Select(e => Regex.Match(
                new StreamReader(e.Open()).ReadToEnd(),
                @"<key>LSMinimumSystemVersion</key>\s*<string>([^<]+)</string>"))
            .Where(m => m.Success)
            .Select(m => Version.Parse(m.Groups[1].Value))
            .ToList();

        // One per xcframework, so a layout change that hides them fails here rather than passing
        // vacuously.
        Assert.Equal(Packages.ExpectedXcFrameworks.Length, declaredByFrameworks.Count);
        Assert.Equal(declaredByFrameworks.Max(), Version.Parse(reference!));
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Package_ships_both_licence_texts_it_is_covered_by(string variant)
    {
        using var package = Packages.OpenPackage(variant);

        var bindings = new StreamReader(Packages.ReadEntry(package, "licenses/LICENSE")).ReadToEnd();
        Assert.Contains("MIT License", bindings, StringComparison.OrdinalIgnoreCase);

        // The GPL and LGPL texts differ only subtly at a glance - the LGPL is titled "GNU LESSER
        // GENERAL PUBLIC LICENSE" - so assert both the file name and the title, to catch the two
        // being swapped as well as a variant being mapped to the wrong licence.
        var expectedFile = $"licenses/{Packages.NativeLicense(variant).Replace("-only", string.Empty)}.txt";
        var expectedTitle = Packages.IsGpl(variant)
            ? "GNU GENERAL PUBLIC LICENSE"
            : "GNU LESSER GENERAL PUBLIC LICENSE";

        var native = new StreamReader(Packages.ReadEntry(package, expectedFile)).ReadToEnd();

        Assert.StartsWith(expectedTitle, native.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("Version 3", native, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Packages.Variants), MemberType = typeof(Packages))]
    public void Symbol_package_is_produced(string variant)
    {
        using var symbols = Packages.OpenPackage(variant, ".snupkg");

        foreach (var tfm in Packages.ExpectedTargetFrameworks)
        {
            var expected = $"lib/{tfm}/{Packages.AssemblyName(variant)}.pdb";
            Assert.True(
                symbols.GetEntry(expected) is not null,
                $"Symbol package for {Packages.PackageId(variant)} is missing '{expected}'.");
        }
    }

    [Fact]
    public void Every_variant_is_packed_with_the_same_version()
    {
        var versions = Packages.Variants
            .Select(row => (string)row[0])
            .Select(variant =>
            {
                using var package = Packages.OpenPackage(variant);
                var nuspec = Packages.ReadNuspec(package, variant);
                return nuspec.Descendants().First(e => e.Name.LocalName == "version").Value.Trim();
            })
            .Distinct()
            .ToList();

        Assert.Single(versions);
    }

    private static string ReadText(ZipArchive package, string entryName)
    {
        var entry = package.GetEntry(entryName);
        Assert.True(entry is not null, $"The package is missing '{entryName}'.");

        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>The slice directory names an xcframework actually carries inside the payload.</summary>
    private static List<string> SlicesOf(ZipArchive payload, string framework) =>
        payload.Entries
            .Where(e => e.FullName.StartsWith($"{framework}.xcframework/", StringComparison.Ordinal))
            .Select(e => e.FullName.Split('/'))
            .Where(parts => parts.Length > 2)
            .Select(parts => parts[1])
            .Where(slice => !slice.EndsWith(".plist", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(slice => slice, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Scans a native binary for an ASCII marker, in chunks so a ~40 MB library does not have to
    /// be turned into a string. Overlapping window, so a match spanning a chunk boundary is found.
    /// </summary>
    private static bool ContainsAscii(Stream stream, string marker)
    {
        var needle = Encoding.ASCII.GetBytes(marker);
        var overlap = needle.Length - 1;
        var buffer = new byte[1 << 20];
        var filled = 0;

        while (true)
        {
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read == 0)
            {
                return false;
            }

            filled += read;

            if (buffer.AsSpan(0, filled).IndexOf(needle) >= 0)
            {
                return true;
            }

            // Carry the tail forward so a marker straddling two reads is still matched.
            if (filled >= overlap)
            {
                buffer.AsSpan(filled - overlap, overlap).CopyTo(buffer);
                filled = overlap;
            }
        }
    }
}
