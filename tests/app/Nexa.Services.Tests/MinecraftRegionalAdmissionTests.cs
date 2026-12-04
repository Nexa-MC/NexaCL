using System.Text;
using System.Text.Json.Nodes;
using Nexa.Services.Minecraft;
using Nexa.Services.Minecraft.Install;
using Nexa.Services.Minecraft.Launch;
using Nexa.Services.Minecraft.Libraries;
using Nexa.Xsr;

namespace Nexa.Services.Tests;

internal static partial class Program
{
    private static async ValueTask MainlandPackUpdateReusesVerifiedLocalBaseWithoutTransfers()
    {
        string temporary = CreateTempDirectory();
        try
        {
            string root = Path.Combine(temporary, "game"), first = Path.Combine(temporary, "old.mrpack"), next = Path.Combine(temporary, "new.mrpack");
            Directory.CreateDirectory(root);
            WriteUpdatePack(first, "1.0", false); WriteUpdatePack(next, "2.0", true);
            var original = await MinecraftModpackArchive.InspectAsync(first);
            string instance;
            var metadata = PackMetadata();
            metadata.HasVerifiedIndexBytes = true;
            using (var international = new InstallFixture(metadata))
            {
                var installed = await international.Install.InstallModpackAsync(new(original, root));
                if (!installed.IsSuccess) throw new InvalidOperationException(installed.Error?.Message);
                instance = installed.Value!.InstanceDirectory;
            }
            int transfers = 0;
            using var mainland = new InstallFixture(metadata, countryPolicy: new("CN"), connectionFactory: url =>
            { transfers++; return new ServingConnection(PayloadFor(url)); });
            var preview = await mainland.Install.PreviewModpackUpdateAsync(new(instance, next));
            var result = await mainland.Install.UpdateModpackAsync(new(preview));
            if (!result.IsSuccess) throw new InvalidOperationException(result.Error?.Message);
            AssertEqual(0, transfers);
            AssertTrue(File.Exists(Path.Combine(instance, "mods", "main-2.jar")));
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static async ValueTask MainlandInstallsStandaloneGameLikeEveryRegion()
    {
        string temporary = CreateTempDirectory();
        try
        {
            foreach (string country in new[] { "CN", "US" })
            {
                string root = Path.Combine(temporary, country);
                var metadata = new FakeMetadata { VanillaJson = VanillaJson(), AssetIndexJson = AssetIndexJson() };
                int transfers = 0;
                using var fixture = new InstallFixture(metadata, countryPolicy: new(country), connectionFactory: url =>
                { Interlocked.Increment(ref transfers); return new ServingConnection(PayloadFor(url)); });
                var result = await fixture.Install.InstallAsync(new(root, "1.20.1"));
                AssertTrue(result.IsSuccess, result.Error?.Message ?? country + " standalone installation failed.");
                AssertEqual(1, metadata.VanillaReads);
                AssertTrue(transfers > 0);
                AssertEqual("JARCONTENT", await File.ReadAllTextAsync(Path.Combine(root, "versions", "1.20.1", "1.20.1.jar")));
            }
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static async Task SeedLocalPackBaseAsync(string root)
    {
        string hash = Sha1Hex("ASSET!");
        foreach (var (relative, content) in new[]
        {
            ("versions/1.20.1/1.20.1.json", VanillaJson().ToJsonString()),
            ("versions/1.20.1/1.20.1.jar", "JARCONTENT"),
            ("libraries/com/example/library/1.0.0/library-1.0.0.jar", "JARCONTENT"),
            ("assets/indexes/5.json", AssetIndexJson().ToJsonString()),
            ($"assets/objects/{hash[..2]}/{hash}", "ASSET!")
        })
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
        }
    }

    private static async ValueTask RegionalModpacksReuseLocalBaseAndDownloadMissingBaseEverywhere()
    {
        string temporary = CreateTempDirectory();
        try
        {
            foreach (var (country, seeded) in new[] { ("CN", true), ("CN", false), ("US", false) })
                foreach (string extension in new[] { "mrpack", "nexapack" })
                {
                    string archive = Path.Combine(temporary, "pack." + extension), root = Path.Combine(temporary, country + seeded + extension);
                    Directory.CreateDirectory(root);
                    if (seeded) await SeedLocalPackBaseAsync(root);
                    if (File.Exists(archive)) File.Delete(archive);
                    WriteLocalJar(archive, ("modrinth.index.json", MrpackIndex().ToJsonString()), ("overrides/config/test.txt", "pack configuration"));
                    var pack = await MinecraftModpackArchive.InspectAsync(archive);
                    var metadata = PackMetadata();
                    // Production asset indexes keep their verified bytes, so a seeded base index matches exactly.
                    metadata.HasVerifiedIndexBytes = seeded;
                    var transfers = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    using var fixture = new InstallFixture(metadata, countryPolicy: new(country), connectionFactory: url =>
                    { transfers.Enqueue(url); return new ServingConnection(PayloadFor(url)); });
                    var result = await fixture.Install.InstallModpackAsync(new(pack, root, IncludeOptional: true));
                    AssertTrue(result.IsSuccess, result.Error?.Message ?? country + " pack installation failed.");
                    string instance = result.Value!.InstanceDirectory;
                    AssertEqual("JARCONTENT", await File.ReadAllTextAsync(Path.Combine(root, "versions", pack.Game, pack.Game + ".jar")));
                    AssertEqual("JARCONTENT", await File.ReadAllTextAsync(Path.Combine(root, "libraries/com/example/library/1.0.0/library-1.0.0.jar")));
                    AssertEqual("ASSET!", await File.ReadAllTextAsync(Path.Combine(root, "assets/objects", Sha1Hex("ASSET!")[..2], Sha1Hex("ASSET!"))));
                    AssertTrue(File.Exists(Path.Combine(root, "assets/indexes/5.json")));
                    AssertTrue(File.Exists(Path.Combine(instance, "mods/required.jar")));
                    AssertTrue(File.Exists(Path.Combine(instance, "mods/optional.jar")));
                    AssertEqual("pack configuration", await File.ReadAllTextAsync(Path.Combine(instance, "config/test.txt")));
                    AssertEqual(1, fixture.InstalledRoots.Count);
                    AssertEqual(1, metadata.VanillaReads);
                    AssertFalse(transfers.IsEmpty);
                    // A verified local base is reused; a missing base is downloaded in every region.
                    AssertEqual(seeded, transfers.All(url => url.StartsWith("https://cdn.modrinth.com/", StringComparison.Ordinal)));
                    AssertEqual(Nexa.Services.Tasks.TaskCenterEntryState.Finished, fixture.Entry().State);
                }
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static async ValueTask MainlandCompletionRepairsEveryMissingBaseKind()
    {
        const string payload = "REPAIRED";
        string hash = Sha1Hex(payload);
        var index = new JsonObject
        {
            ["objects"] = new JsonObject
            {
                ["minecraft/sounds/test.ogg"] = new JsonObject { ["hash"] = hash, ["size"] = payload.Length },
            }
        }.ToJsonString();
        using var fixture = new CompletionFixture(Encoding.UTF8.GetBytes(index), countryPolicy: new("CN"));
        string game = Path.Combine(fixture.Root, "versions", "1.20.1");
        string indexPath = Path.Combine(fixture.Root, "assets", "indexes", "5.json");
        string clientPath = Path.Combine(game, "1.20.1.jar");
        string libraryPath = Path.Combine(fixture.Root, "libraries", "example", "base", "1", "base-1.jar");
        string objectPath = Path.Combine(fixture.Root, "assets", "objects", hash[..2], hash);
        var version = JsonNode.Parse("""
            {"id":"1.20.1","assetIndex":{"id":"5","url":"https://piston-meta.mojang.com/index/5.json"},
             "downloads":{"client":{"url":"https://piston-data.mojang.com/client.jar"}},
             "libraries":[{"name":"example:base:1","downloads":{"artifact":{"path":"example/base/1/base-1.jar",
               "url":"https://libraries.minecraft.net/example/base.jar"}}}]}
            """)!.AsObject();
        version["assetIndex"]!["sha1"] = Sha1Hex(index); version["assetIndex"]!["size"] = Encoding.UTF8.GetByteCount(index);
        version["downloads"]!["client"]!["sha1"] = hash; version["downloads"]!["client"]!["size"] = payload.Length;
        version["libraries"]![0]!["downloads"]!["artifact"]!["sha1"] = hash;
        version["libraries"]![0]!["downloads"]!["artifact"]!["size"] = payload.Length;
        foreach (var path in new[] { indexPath, clientPath, libraryPath, objectPath }) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(Path.Combine(game, "1.20.1.json"), version.ToJsonString());
        await File.WriteAllTextAsync(indexPath, index);
        foreach (var path in new[] { clientPath, libraryPath, objectPath }) await File.WriteAllTextAsync(path, payload);
        var instance = new MinecraftInstanceDescriptor("1.20.1", game, "1.20.1",
            new MinecraftVersionDescriptor("1.20.1", game, Path.Combine(game, "1.20.1.json"), null, null, null, null,
                new MinecraftVersionClassification("1.20.1", "release", MinecraftVersionCategory.Release, null)), new MinecraftInstanceMetadata());
        var manifests = await MinecraftVersionJsonReader.ResolveAsync(instance, fixture.Root);
        foreach (string missing in new[] { clientPath, indexPath, libraryPath, objectPath })
        {
            File.Delete(missing);
            await Complete();
            // Identical payload hashes may be satisfied from the verified download cache, so the
            // restored file itself is the evidence; no region refuses the repair.
            AssertTrue(File.Exists(missing), "Not repaired: " + Path.GetFileName(missing));
            AssertEqual(missing == indexPath ? index : payload, await File.ReadAllTextAsync(missing));
            int repaired = fixture.RequestedUrls.Count;
            await Complete();
            AssertEqual(repaired, fixture.RequestedUrls.Count);
        }

        // Loader libraries are repaired the same way.
        string loaderPath = Path.Combine(fixture.Root, "libraries", "loader", "extra", "1", "extra-1.jar");
        var loader = JsonNode.Parse("""
            {"id":"fabric","inheritsFrom":"1.20.1","libraries":[{"name":"loader:extra:1",
              "downloads":{"artifact":{"path":"loader/extra/1/extra-1.jar","url":"https://maven.fabricmc.net/extra.jar"}}}]}
            """)!.AsObject();
        loader["libraries"]![0]!["downloads"]!["artifact"]!["sha1"] = hash;
        loader["libraries"]![0]!["downloads"]!["artifact"]!["size"] = payload.Length;
        manifests = new(loader, [version]);
        await Complete();
        AssertEqual(payload, await File.ReadAllTextAsync(loaderPath));

        Task Complete() => fixture.Completion.CompleteAsync(fixture.Root, instance, manifests,
            new MinecraftLaunchPlatform(MinecraftLibraryOperatingSystem.Win32, "10.0", true, false), "offline", fixture.Progress, default).AsTask();
    }
}
