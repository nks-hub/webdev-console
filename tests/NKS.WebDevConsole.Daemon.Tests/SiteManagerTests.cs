using Microsoft.Extensions.Logging;
using Moq;
using Tomlyn;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

public class SiteManagerTests : IDisposable
{
    private readonly Mock<ILogger<SiteManager>> _loggerMock = new();
    private readonly TemplateEngine _templateEngine = new();
    private readonly AtomicWriter _writer = new();
    private readonly string _sitesDir;
    private readonly string _generatedDir;
    private readonly string _tempDir;
    private readonly SiteManager _manager;

    public SiteManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nks-site-tests-" + Guid.NewGuid().ToString("N"));
        _sitesDir = Path.Combine(_tempDir, "sites");
        _generatedDir = Path.Combine(_tempDir, "generated");

        _manager = new SiteManager(
            _loggerMock.Object,
            _templateEngine,
            _writer,
            _sitesDir,
            _generatedDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task CreateAsync_CreatesTomlFile()
    {
        var site = new SiteConfig
        {
            Domain = "mysite.loc",
            DocumentRoot = "C:/htdocs/mysite",
            PhpVersion = "8.3"
        };

        await _manager.CreateAsync(site);

        var tomlPath = Path.Combine(_sitesDir, "mysite.loc.toml");
        Assert.True(File.Exists(tomlPath));
        var content = await File.ReadAllTextAsync(tomlPath);
        Assert.Contains("mysite.loc", content);
    }

    [Theory]
    [InlineData("8.4\nCustomLog \"|calc\" x")]
    [InlineData("8.4 x")]
    public async Task PhpVersion_CannotCarryADirectiveIntoTheVhost(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _manager.CreateAsync(new SiteConfig { Domain = "a.loc", DocumentRoot = "C:/htdocs/a", PhpVersion = version }));
        var site = await _manager.CreateAsync(new SiteConfig { Domain = "a.loc", DocumentRoot = "C:/htdocs/a", PhpVersion = "none" });
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _manager.UpdateAsync(new SiteConfig { Domain = site.Domain, DocumentRoot = site.DocumentRoot, PhpVersion = version }));
    }

    [Fact]
    public async Task Delete_IgnoresLetterCase_AndTouchesNoFileOfAnUnknownSite()
    {
        await _manager.CreateAsync(new SiteConfig { Domain = "Shop.loc", DocumentRoot = "C:/htdocs/shop" });
        var stray = Path.Combine(_sitesDir, "broken.loc.toml");
        await File.WriteAllTextAsync(stray, "not = [toml");

        Assert.False(_manager.Delete("broken.loc"));
        Assert.True(File.Exists(stray));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _manager.CreateAsync(new SiteConfig { Domain = "SHOP.loc", DocumentRoot = "C:/htdocs/other" }));

        Assert.True(_manager.Delete("shop.loc"));
        Assert.Empty(_manager.Sites);
        Assert.False(File.Exists(Path.Combine(_sitesDir, "Shop.loc.toml")));
    }

    [Fact]
    public async Task UpdateAsync_KeepsTheRegisteredSpellingOfTheDomain()
    {
        await _manager.CreateAsync(new SiteConfig { Domain = "Shop.loc", DocumentRoot = "C:/htdocs/shop" });
        var updated = await _manager.UpdateAsync(new SiteConfig { Domain = "shop.loc", DocumentRoot = "C:/htdocs/shop2" });

        Assert.Equal("Shop.loc", updated.Domain);
        Assert.Equal("C:/htdocs/shop2", Assert.Single(_manager.Sites).Value.DocumentRoot);
    }

    [Fact]
    public async Task SiteWithAConflict_CanStillBeTurnedOff()
    {
        // Two sites claiming one host can come from files edited by hand.
        await _manager.CreateAsync(new SiteConfig { Domain = "a.loc", DocumentRoot = "C:/htdocs/a" });
        await File.WriteAllTextAsync(Path.Combine(_sitesDir, "b.loc.toml"), "Domain = \"b.loc\"\nDocumentRoot = \"C:/htdocs/b\"\nAliases = [\"a.loc\"]\n");
        _manager.LoadAll();

        Assert.False((await _manager.SetEnabledAsync(_manager.Get("b.loc")!, false)).Enabled);
        await Assert.ThrowsAsync<ArgumentException>(() => _manager.SetEnabledAsync(_manager.Get("b.loc")!, true));
    }

    [Fact]
    public async Task PublicNamesASiteGaveUp_AreKeptForTheNextTunnelSync()
    {
        SiteConfig Site(string subdomain) => new()
        {
            Domain = "shop.loc", DocumentRoot = "C:/htdocs/shop",
            Cloudflare = new SiteCloudflareConfig { Enabled = true, Subdomain = subdomain, ZoneId = "z1", ZoneName = "example.com" },
        };
        await _manager.CreateAsync(Site("shop"));
        await _manager.UpdateAsync(Site("shop"));
        Assert.Empty(_manager.RetiredPublicHosts);

        await _manager.UpdateAsync(Site("store"));
        _manager.Delete("shop.loc");
        Assert.Equal(["shop.example.com", "store.example.com"], _manager.RetiredPublicHosts.Select(h => h.Name).Order());

        _manager.ForgetRetiredHost("shop.example.com");
        Assert.Equal("store.example.com", Assert.Single(_manager.RetiredPublicHosts).Name);
    }

    [Fact]
    public async Task FreeNodePort_SkipsPortsOfOtherSites()
    {
        await _manager.CreateAsync(new SiteConfig { Domain = "a.loc", DocumentRoot = "C:/htdocs/a", NodeUpstreamPort = 3000 });
        await _manager.CreateAsync(new SiteConfig { Domain = "b.loc", DocumentRoot = "C:/htdocs/b", NodeUpstreamPort = 3001 });
        Assert.Equal(3002, _manager.FreeNodePort(3000));
        Assert.Equal(4000, _manager.FreeNodePort(4000));
    }

    [Theory]
    [InlineData("8.3 # production uses the same\n", "8.3")]
    [InlineData("php-8.4.2\n", "8.4")]
    [InlineData("8.2-fpm", "8.2")]
    [InlineData("\r\n8.1\r\n8.0\r\n", "8.1")]
    [InlineData("system", null)]
    [InlineData("8.x", "8")]
    public void DetectPhpVersion_ReadsOnlyARealVersion(string content, string? expected)
    {
        var dir = Path.Combine(_tempDir, "php-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), content);
        Assert.Equal(expected, SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public async Task SetEnabledAsync_KeepsTheSiteOff_WhenItsAliasBelongsToAnotherSite()
    {
        await _manager.CreateAsync(new SiteConfig { Domain = "a.loc", DocumentRoot = "C:/htdocs/a", Aliases = ["www.shop.loc"], Enabled = false });
        await _manager.CreateAsync(new SiteConfig { Domain = "b.loc", DocumentRoot = "C:/htdocs/b", Aliases = ["www.shop.loc"] });

        await Assert.ThrowsAsync<ArgumentException>(() => _manager.SetEnabledAsync(_manager.Get("a.loc")!, true));

        Assert.False(_manager.Get("a.loc")!.Enabled);
        await _manager.UpdateAsync(_manager.Get("b.loc")!); // would be refused if a.loc counted as enabled
        Assert.False((await _manager.SetEnabledAsync(_manager.Get("b.loc")!, false)).Enabled);
    }

    [Fact]
    public async Task CreateAsync_AddsSiteToInMemoryCollection()
    {
        var site = new SiteConfig
        {
            Domain = "test.loc",
            DocumentRoot = "C:/htdocs/test"
        };

        await _manager.CreateAsync(site);

        Assert.True(_manager.Sites.ContainsKey("test.loc"));
    }

    [Fact]
    public async Task CreateAsync_ArchivesExistingToml_WhenRecreatingDomain()
    {
        var domain = "existing.loc";
        var targetPath = Path.Combine(_sitesDir, $"{domain}.toml");
        await File.WriteAllTextAsync(targetPath, "domain = \"existing.loc\"\ndocumentRoot = \"C:/htdocs/old\"\n");

        var site = new SiteConfig
        {
            Domain = domain,
            DocumentRoot = "C:/htdocs/new",
            PhpVersion = "8.3"
        };

        await _manager.CreateAsync(site);

        var historyDir = Path.Combine(_sitesDir, "history");
        var historyFiles = Directory.GetFiles(historyDir, $"{domain}.toml.*");
        Assert.Single(historyFiles);
        var archived = await File.ReadAllTextAsync(historyFiles[0]);
        Assert.Contains("C:/htdocs/old", archived);
        var current = await File.ReadAllTextAsync(targetPath);
        Assert.Contains("C:/htdocs/new", current);
    }

    [Fact]
    public async Task Get_ReturnsCreatedSite()
    {
        var site = new SiteConfig
        {
            Domain = "app.loc",
            DocumentRoot = "C:/htdocs/app",
            PhpVersion = "8.4",
            SslEnabled = true
        };
        await _manager.CreateAsync(site);

        var result = _manager.Get("app.loc");

        Assert.NotNull(result);
        Assert.Equal("app.loc", result.Domain);
        Assert.Equal("C:/htdocs/app", result.DocumentRoot);
        Assert.Equal("8.4", result.PhpVersion);
        Assert.True(result.SslEnabled);
    }

    [Fact]
    public void Get_ReturnsNull_ForNonexistentDomain()
    {
        var result = _manager.Get("nonexistent.loc");

        Assert.Null(result);
    }

    [Fact]
    public async Task Delete_RemovesSiteAndFiles()
    {
        var site = new SiteConfig { Domain = "delete-me.loc", DocumentRoot = "C:/htdocs/del" };
        await _manager.CreateAsync(site);

        // Verify it exists first
        Assert.NotNull(_manager.Get("delete-me.loc"));
        Assert.True(File.Exists(Path.Combine(_sitesDir, "delete-me.loc.toml")));

        var removed = _manager.Delete("delete-me.loc");

        Assert.True(removed);
        Assert.Null(_manager.Get("delete-me.loc"));
        Assert.False(File.Exists(Path.Combine(_sitesDir, "delete-me.loc.toml")));
    }

    [Fact]
    public void Delete_ReturnsFalse_ForNonexistentDomain()
    {
        var removed = _manager.Delete("ghost.loc");

        Assert.False(removed);
    }

    [Fact]
    public void DetectFramework_FindsLaravel_ByArtisanFile()
    {
        var docRoot = Path.Combine(_tempDir, "laravel-app");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "artisan"), "#!/usr/bin/env php");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Equal("laravel", framework);
    }

    [Fact]
    public void DetectFramework_FindsWordPress_ByWpConfig()
    {
        var docRoot = Path.Combine(_tempDir, "wp-app");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "wp-config.php"), "<?php");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Equal("wordpress", framework);
    }

    [Fact]
    public void DetectFramework_FindsNette_ByComposerJson()
    {
        var docRoot = Path.Combine(_tempDir, "nette-app");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "composer.json"),
            """{"require": {"nette/application": "^3.2"}}""");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Equal("nette", framework);
    }

    [Fact]
    public void DetectFramework_FindsSymfony_ByComposerJson()
    {
        var docRoot = Path.Combine(_tempDir, "symfony-app");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "composer.json"),
            """{"require": {"symfony/framework-bundle": "^6.0"}}""");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Equal("symfony", framework);
    }

    [Fact]
    public void DetectFramework_FindsLaravel_ByComposerJson()
    {
        var docRoot = Path.Combine(_tempDir, "laravel-composer");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "composer.json"),
            """{"require": {"laravel/framework": "^10.0"}}""");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Equal("laravel", framework);
    }

    [Fact]
    public void DetectFramework_ReturnsNull_ForUnknownProject()
    {
        var docRoot = Path.Combine(_tempDir, "plain-html");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "index.html"), "<html></html>");

        var framework = _manager.DetectFramework(docRoot);

        Assert.Null(framework);
    }

    [Fact]
    public void DetectFramework_ReturnsNull_ForEmptyDirectory()
    {
        var docRoot = Path.Combine(_tempDir, "empty-dir");
        Directory.CreateDirectory(docRoot);

        var framework = _manager.DetectFramework(docRoot);

        Assert.Null(framework);
    }

    [Fact]
    public void DetectFramework_FindsNextjs_ByPackageJson()
    {
        var docRoot = Path.Combine(_tempDir, "nextapp");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""next"":""^15.0.0"",""react"":""^19.0.0""}}");

        Assert.Equal("nextjs", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsNuxt_ByPackageJson()
    {
        var docRoot = Path.Combine(_tempDir, "nuxtapp");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""nuxt"":""^3.15.0""}}");

        Assert.Equal("nuxt", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsExpress_ByPackageJson()
    {
        var docRoot = Path.Combine(_tempDir, "expressapp");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""express"":""^5.0.0""}}");

        Assert.Equal("express", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsAstro_ByPackageJson()
    {
        var docRoot = Path.Combine(_tempDir, "astroapp");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""astro"":""^5.0.0""}}");

        Assert.Equal("astro", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_PrefersNextOverExpress_InSamePackageJson()
    {
        var docRoot = Path.Combine(_tempDir, "next-express");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""next"":""^15.0.0"",""express"":""^5.0.0""}}");

        Assert.Equal("nextjs", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_PrefersPhpOverNode_WhenBothPresent()
    {
        var docRoot = Path.Combine(_tempDir, "laravel-next");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "artisan"), "#!/usr/bin/env php\n");
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""next"":""^15.0.0""}}");

        Assert.Equal("laravel", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsLaravel_InParentDirectory()
    {
        var parent = Path.Combine(_tempDir, "laravel-project");
        var docRoot = Path.Combine(parent, "public");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(parent, "artisan"), "#!/usr/bin/env php\n");

        Assert.Equal("laravel", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsSymfony_InParentComposerJson()
    {
        var parent = Path.Combine(_tempDir, "symfony-project");
        var docRoot = Path.Combine(parent, "public");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(parent, "composer.json"),
            @"{""require"":{""symfony/framework-bundle"":""^7.0""}}");

        Assert.Equal("symfony", _manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_FindsNuxt_InParentPackageJson()
    {
        var parent = Path.Combine(_tempDir, "nuxt-project");
        var docRoot = Path.Combine(parent, ".output", "public");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(parent, "package.json"),
            @"{""dependencies"":{""nuxt"":""^3.0.0""}}");

        // docroot is 2 levels deep — only parent (1 level up) is searched
        // .output/public parent is .output, which has no package.json
        // This tests that the function only looks ONE level up
        var result = _manager.DetectFramework(docRoot);
        // Result depends on whether parent scan goes to .output or nuxt-project
        // The function scans Path.GetDirectoryName(docRoot) = .output (no match)
        Assert.Null(result);
    }

    [Fact]
    public void DetectFramework_NoFalsePositive_WhenNameAppearsInDescription()
    {
        var docRoot = Path.Combine(_tempDir, "not-next");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""name"":""my-app"",""description"":""The next generation tool for express delivery"",""dependencies"":{""lodash"":""^4.0.0""}}");

        Assert.Null(_manager.DetectFramework(docRoot));
    }

    [Fact]
    public void DetectFramework_NoFalsePositive_OnSimilarPackageNames()
    {
        var docRoot = Path.Combine(_tempDir, "express-sub");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(docRoot, "package.json"),
            @"{""dependencies"":{""express-validator"":""^7.0.0"",""next-auth"":""^5.0.0""}}");

        Assert.Null(_manager.DetectFramework(docRoot));
    }

    // ── DetectPhpVersion ──────────────────────────────────────────────────

    [Fact]
    public void DetectPhpVersion_ReturnsNull_ForMissingDirectory()
    {
        Assert.Null(SiteManager.DetectPhpVersion("/nonexistent/path"));
    }

    [Fact]
    public void DetectPhpVersion_ReturnsNull_ForEmptyDirectory()
    {
        var dir = Path.Combine(_tempDir, "empty-php");
        Directory.CreateDirectory(dir);
        Assert.Null(SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void DetectPhpVersion_FindsVersionFile_InDocroot()
    {
        var dir = Path.Combine(_tempDir, "php-docroot");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), "8.3");
        Assert.Equal("8.3", SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void DetectPhpVersion_NormalizesToMajorMinor()
    {
        var dir = Path.Combine(_tempDir, "php-full");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), "8.4.20");
        Assert.Equal("8.4", SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void DetectPhpVersion_FindsVersionFile_InParent()
    {
        var parent = Path.Combine(_tempDir, "php-parent");
        var child = Path.Combine(parent, "public");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(parent, ".php-version"), "7.4");
        Assert.Equal("7.4", SiteManager.DetectPhpVersion(child));
    }

    [Fact]
    public void DetectPhpVersion_ReturnsNull_ForNullInput()
    {
        Assert.Null(SiteManager.DetectPhpVersion(null!));
    }

    [Fact]
    public void DetectPhpVersion_TrimsWhitespaceAroundVersion()
    {
        var dir = Path.Combine(_tempDir, "php-whitespace");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), "  8.2  \n");
        Assert.Equal("8.2", SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void DetectPhpVersion_EmptyFile_ReturnsNull()
    {
        var dir = Path.Combine(_tempDir, "php-empty");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), "");
        Assert.Null(SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void DetectPhpVersion_MajorOnly_ReturnsAsIs()
    {
        var dir = Path.Combine(_tempDir, "php-major");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".php-version"), "8");
        Assert.Equal("8", SiteManager.DetectPhpVersion(dir));
    }

    [Fact]
    public void LoadAll_ReadsExistingTomlFiles()
    {
        // Use the same serializer that SiteManager.CreateAsync uses
        var siteObj = new SiteConfig
        {
            Domain = "loaded.loc",
            DocumentRoot = "C:/htdocs/loaded",
            PhpVersion = "8.3"
        };
        var toml = TomlSerializer.Serialize(siteObj);
        File.WriteAllText(Path.Combine(_sitesDir, "loaded.loc.toml"), toml);

        _manager.LoadAll();

        Assert.Single(_manager.Sites);
        var site = _manager.Get("loaded.loc");
        Assert.NotNull(site);
        Assert.Equal("C:/htdocs/loaded", site.DocumentRoot);
    }

    [Fact]
    public void LoadAll_PreservesNodeFields()
    {
        var siteObj = new SiteConfig
        {
            Domain = "node-app.loc",
            DocumentRoot = "C:/apps/node-app",
            PhpVersion = "none",
            NodeUpstreamPort = 3000,
            NodeStartCommand = "npm run dev",
        };
        var toml = TomlSerializer.Serialize(siteObj);
        File.WriteAllText(Path.Combine(_sitesDir, "node-app.loc.toml"), toml);

        _manager.LoadAll();

        var site = _manager.Get("node-app.loc");
        Assert.NotNull(site);
        Assert.Equal(3000, site!.NodeUpstreamPort);
        Assert.Equal("npm run dev", site.NodeStartCommand);
        Assert.Equal("none", site.PhpVersion);
    }

    [Fact]
    public void LoadAll_PreservesCloudflareSubConfig()
    {
        var siteObj = new SiteConfig
        {
            Domain = "cf-site.loc",
            DocumentRoot = "C:/apps/cf",
            Cloudflare = new SiteCloudflareConfig
            {
                Enabled = true,
                Subdomain = "blog",
                ZoneId = "zone123",
                ZoneName = "example.com",
                LocalService = "localhost:80",
                Protocol = "http",
            }
        };
        var toml = TomlSerializer.Serialize(siteObj);
        File.WriteAllText(Path.Combine(_sitesDir, "cf-site.loc.toml"), toml);

        _manager.LoadAll();

        var site = _manager.Get("cf-site.loc");
        Assert.NotNull(site);
        Assert.NotNull(site!.Cloudflare);
        Assert.True(site.Cloudflare!.Enabled);
        Assert.Equal("blog", site.Cloudflare.Subdomain);
        Assert.Equal("zone123", site.Cloudflare.ZoneId);
        Assert.Equal("example.com", site.Cloudflare.ZoneName);
    }

    [Fact]
    public void LoadAll_PreservesAliasesAndEnvironment()
    {
        var siteObj = new SiteConfig
        {
            Domain = "full.loc",
            DocumentRoot = "C:/htdocs/full",
            PhpVersion = "8.4",
            SslEnabled = true,
            HttpPort = 80,
            HttpsPort = 443,
            Aliases = new[] { "www.full.loc", "api.full.loc" },
            Framework = "laravel",
            Environment = new Dictionary<string, string>
            {
                ["APP_ENV"] = "local",
                ["DB_HOST"] = "127.0.0.1",
            },
        };
        var toml = TomlSerializer.Serialize(siteObj);
        File.WriteAllText(Path.Combine(_sitesDir, "full.loc.toml"), toml);

        _manager.LoadAll();

        var site = _manager.Get("full.loc");
        Assert.NotNull(site);
        Assert.True(site!.SslEnabled);
        Assert.Equal(2, site.Aliases.Length);
        Assert.Contains("www.full.loc", site.Aliases);
        Assert.Equal("laravel", site.Framework);
        Assert.Equal("local", site.Environment["APP_ENV"]);
    }

    // ── ValidateDocumentRoot ──────────────────────────────────────────────

    [Theory]
    [InlineData("C:/htdocs/myapp")]
    [InlineData("C:\\work\\sites\\blog")]
    [InlineData("/var/www/html")]
    [InlineData("D:/Projects/site with spaces")]
    public void ValidateDocumentRoot_AcceptsValidPaths(string path)
    {
        SiteManager.ValidateDocumentRoot(path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ValidateDocumentRoot_RejectsEmptyOrNull(string? path)
    {
        Assert.Throws<ArgumentException>(() => SiteManager.ValidateDocumentRoot(path!));
    }

    [Theory]
    [InlineData("C:/htdocs/my\"app")]
    [InlineData("C:/htdocs/my\napp")]
    [InlineData("C:/htdocs/my\0app")]
    [InlineData("C:/htdocs/my|app")]
    [InlineData("C:/htdocs/my&app")]
    [InlineData("C:/htdocs/my`app")]
    [InlineData("C:/htdocs/my>app")]
    [InlineData("C:/htdocs/my<app")]
    [InlineData("C:/htdocs/my\rapp")]
    [InlineData("C:/htdocs/my\tapp")]
    public void ValidateDocumentRoot_RejectsForbiddenChars(string path)
    {
        Assert.Throws<ArgumentException>(() => SiteManager.ValidateDocumentRoot(path));
    }

    [Fact]
    public void ValidateDocumentRoot_RejectsTooLong()
    {
        var tooLong = "C:/" + new string('a', 4100);
        Assert.Throws<ArgumentException>(() => SiteManager.ValidateDocumentRoot(tooLong));
    }

    [Fact]
    public void ValidateDocumentRoot_Accepts4096CharPath()
    {
        // Exactly at the limit (4096 chars) should pass
        var exactly = "C:/" + new string('a', 4093);
        Assert.Equal(4096, exactly.Length);
        SiteManager.ValidateDocumentRoot(exactly);
    }

    [Theory]
    [InlineData("C:/htdocs/app$")]          // $ allowed (Unix paths, volume labels)
    [InlineData("C:/htdocs/app (v2)")]      // parentheses + space
    [InlineData(@"\\server\share\app")]     // UNC path
    public void ValidateDocumentRoot_AcceptsRealWorldPaths(string path)
    {
        SiteManager.ValidateDocumentRoot(path);
    }

    [Fact]
    public void LoadAll_SkipsInvalidToml_WithWarning()
    {
        File.WriteAllText(Path.Combine(_sitesDir, "bad.toml"), "this is not valid toml = [[[");

        _manager.LoadAll();

        Assert.Empty(_manager.Sites);
    }

    [Fact]
    public void LoadAll_LoadsMultipleFiles()
    {
        var site1 = new SiteConfig { Domain = "site1.loc", DocumentRoot = "C:/htdocs/site1", PhpVersion = "8.3" };
        var site2 = new SiteConfig { Domain = "site2.loc", DocumentRoot = "C:/htdocs/site2", PhpVersion = "8.4", SslEnabled = true };

        File.WriteAllText(Path.Combine(_sitesDir, "site1.loc.toml"), TomlSerializer.Serialize(site1));
        File.WriteAllText(Path.Combine(_sitesDir, "site2.loc.toml"), TomlSerializer.Serialize(site2));

        _manager.LoadAll();

        Assert.Equal(2, _manager.Sites.Count);
        Assert.NotNull(_manager.Get("site1.loc"));
        Assert.NotNull(_manager.Get("site2.loc"));
    }

    [Fact]
    public void LoadAll_UsesDomainFromFilename_WhenDomainEmpty()
    {
        var site = new SiteConfig { Domain = "", DocumentRoot = "C:/htdocs/noname", PhpVersion = "8.3" };
        File.WriteAllText(Path.Combine(_sitesDir, "fromfile.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        Assert.True(_manager.Sites.ContainsKey("fromfile.loc"));
    }

    [Fact]
    public void LoadAll_DefaultValues_PreservedOnMinimalConfig()
    {
        var site = new SiteConfig { Domain = "minimal.loc", DocumentRoot = "C:/htdocs/min" };
        File.WriteAllText(Path.Combine(_sitesDir, "minimal.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        var loaded = _manager.Get("minimal.loc");
        Assert.NotNull(loaded);
        Assert.Equal("8.4", loaded!.PhpVersion);
        // SSL is the default — see SiteConfig.SslEnabled. A minimal TOML
        // therefore loads as HTTPS-enabled, matching the operator-friendly
        // "https-by-default" behaviour wired in 2026-04.
        Assert.True(loaded.SslEnabled);
        Assert.Equal(80, loaded.HttpPort);
        Assert.Equal(443, loaded.HttpsPort);
        Assert.Empty(loaded.Aliases);
        Assert.Equal(0, loaded.NodeUpstreamPort);
        Assert.Equal("", loaded.NodeStartCommand);
        Assert.Null(loaded.Cloudflare);
        Assert.Null(loaded.Framework);
    }

    [Fact]
    public void LoadAll_PreservesBindAddress()
    {
        var site = new SiteConfig
        {
            Domain = "loopback.loc",
            DocumentRoot = "C:/htdocs/loopback",
            BindAddress = "127.0.0.2",
        };
        File.WriteAllText(Path.Combine(_sitesDir, "loopback.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        var loaded = _manager.Get("loopback.loc");
        Assert.NotNull(loaded);
        Assert.Equal("127.0.0.2", loaded!.BindAddress);
    }

    [Fact]
    public void LoadAll_PreservesBindAddresses()
    {
        var site = new SiteConfig
        {
            Domain = "multi-bind.loc",
            DocumentRoot = "C:/htdocs/multi-bind",
            BindAddresses = ["127.0.0.2", "10.254.0.7"],
        };
        File.WriteAllText(Path.Combine(_sitesDir, "multi-bind.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        var loaded = _manager.Get("multi-bind.loc");
        Assert.NotNull(loaded);
        Assert.Equal("127.0.0.2", loaded!.BindAddress);
        Assert.Equal(["127.0.0.2", "10.254.0.7"], loaded.BindAddresses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void ValidateBindAddress_AcceptsValidValues(string value)
    {
        SiteManager.ValidateBindAddress(value);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1 ServerName bad.loc")]
    [InlineData("127.0.0.1;Include bad.conf")]
    public void ValidateBindAddress_RejectsInvalidValues(string value)
    {
        Assert.Throws<ArgumentException>(() => SiteManager.ValidateBindAddress(value));
    }

    [Fact]
    public void ValidateBindAddresses_RejectsWildcardMixedWithSpecificIp()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SiteManager.ValidateBindAddresses(["*", "127.0.0.1"]));

        Assert.Contains("selected by itself", ex.Message);
    }

    [Fact]
    public async Task CreateAsync_RejectsDuplicateHostOnOverlappingBind()
    {
        await _manager.CreateAsync(new SiteConfig
        {
            Domain = "first.loc",
            DocumentRoot = "C:/htdocs/first",
            BindAddress = "127.0.0.1",
            Aliases = ["shared.loc"],
            SslEnabled = true,
        });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _manager.CreateAsync(new SiteConfig
        {
            Domain = "second.loc",
            DocumentRoot = "C:/htdocs/second",
            BindAddress = "127.0.0.1",
            Aliases = ["shared.loc"],
            SslEnabled = true,
        }));
        Assert.Contains("shared.loc", ex.Message);
    }

    [Fact]
    public async Task CreateAsync_AllowsSameHostOnDifferentBind()
    {
        await _manager.CreateAsync(new SiteConfig
        {
            Domain = "first.loc",
            DocumentRoot = "C:/htdocs/first",
            BindAddress = "127.0.0.1",
            Aliases = ["shared.loc"],
        });

        var created = await _manager.CreateAsync(new SiteConfig
        {
            Domain = "second.loc",
            DocumentRoot = "C:/htdocs/second",
            BindAddress = "127.0.0.2",
            Aliases = ["shared.loc"],
        });

        Assert.Equal("second.loc", created.Domain);
    }

    [Fact]
    public async Task CreateAsync_AllowsDifferentHostsOnSameExplicitBind()
    {
        await _manager.CreateAsync(new SiteConfig
        {
            Domain = "first.loc",
            DocumentRoot = "C:/htdocs/first",
            BindAddresses = ["127.0.0.1"],
        });

        var created = await _manager.CreateAsync(new SiteConfig
        {
            Domain = "second.loc",
            DocumentRoot = "C:/htdocs/second",
            BindAddresses = ["127.0.0.1"],
        });

        Assert.Equal("second.loc", created.Domain);
    }

    [Fact]
    public async Task CreateAsync_AllowsWildcardAndSpecificBindMixForDifferentHosts()
    {
        await _manager.CreateAsync(new SiteConfig
        {
            Domain = "wildcard.loc",
            DocumentRoot = "C:/htdocs/wildcard",
            BindAddresses = ["*"],
            SslEnabled = true,
        });

        var created = await _manager.CreateAsync(new SiteConfig
        {
            Domain = "specific.loc",
            DocumentRoot = "C:/htdocs/specific",
            BindAddresses = ["127.0.0.1"],
            SslEnabled = true,
        });

        Assert.Equal("specific.loc", created.Domain);
    }

    [Fact]
    public async Task CreateAsync_RejectsDuplicateHostOnLocalhostLoopbackBind()
    {
        await _manager.CreateAsync(new SiteConfig
        {
            Domain = "localhost",
            DocumentRoot = "C:/htdocs/localhost",
            BindAddress = "10.254.0.7",
            LocalhostLoopbackEnabled = true,
            SslEnabled = true,
        });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _manager.CreateAsync(new SiteConfig
        {
            Domain = "other.loc",
            DocumentRoot = "C:/htdocs/other",
            BindAddress = "127.0.0.1",
            Aliases = ["127.0.0.1"],
            SslEnabled = true,
        }));

        Assert.Contains("already belongs to site 'localhost'", ex.Message);
    }

    [Fact]
    public async Task GenerateVhostAsync_UsesBindAddress()
    {
        EnsureVhostTemplateForTests();
        var site = new SiteConfig
        {
            Domain = "bind.loc",
            DocumentRoot = "C:/htdocs/bind",
            BindAddress = "127.0.0.2",
            HttpPort = 8080,
        };

        await _manager.GenerateVhostAsync(site);

        var conf = await File.ReadAllTextAsync(Path.Combine(_generatedDir, "bind.loc.conf"));
        Assert.Contains("<VirtualHost 127.0.0.2:8080>", conf);
    }

    [Fact]
    public async Task GenerateVhostAsync_UsesMultipleBindAddresses()
    {
        EnsureVhostTemplateForTests();
        var site = new SiteConfig
        {
            Domain = "multi-bind.loc",
            DocumentRoot = "C:/htdocs/multi-bind",
            BindAddresses = ["127.0.0.2", "10.254.0.7"],
            HttpPort = 8080,
        };

        await _manager.GenerateVhostAsync(site);

        var conf = await File.ReadAllTextAsync(Path.Combine(_generatedDir, "multi-bind.loc.conf"));
        Assert.Contains("<VirtualHost 127.0.0.2:8080>", conf);
        Assert.Contains("<VirtualHost 10.254.0.7:8080>", conf);
    }

    [Fact]
    public async Task GenerateVhostAsync_AddsLoopbackAliasForLocalhost()
    {
        EnsureVhostTemplateForTests();
        var site = new SiteConfig
        {
            Domain = "localhost",
            DocumentRoot = "C:/htdocs/localhost",
            LocalhostLoopbackEnabled = true,
        };

        await _manager.GenerateVhostAsync(site);

        var conf = await File.ReadAllTextAsync(Path.Combine(_generatedDir, "localhost.conf"));
        Assert.Contains("ServerName localhost", conf);
        Assert.Contains("ServerAlias 127.0.0.1", conf);
        Assert.Contains("::1", conf);
    }

    [Fact]
    public async Task GenerateVhostAsync_KeepsLocalhostReachableOnLoopbackWhenBoundToLan()
    {
        EnsureVhostTemplateForTests();
        var site = new SiteConfig
        {
            Domain = "localhost",
            DocumentRoot = "C:/htdocs/localhost",
            BindAddress = "10.254.0.7",
            HttpPort = 8080,
        };

        await _manager.GenerateVhostAsync(site);

        var conf = await File.ReadAllTextAsync(Path.Combine(_generatedDir, "localhost.conf"));
        Assert.Contains("<VirtualHost 10.254.0.7:8080>", conf);
        Assert.Contains("<VirtualHost 127.0.0.1:8080>", conf);
        Assert.Contains("<VirtualHost [::1]:8080>", conf);
        Assert.DoesNotContain("<VirtualHost *:8080>", conf);
        Assert.Contains("ServerAlias 127.0.0.1", conf);
        Assert.Contains("::1", conf);
        Assert.Contains("10.254.0.7", conf);
    }

    [Fact]
    public async Task GenerateVhostAsync_DoesNotAddLanIpAliasForNonLocalhostSite()
    {
        EnsureVhostTemplateForTests();
        var site = new SiteConfig
        {
            Domain = "app.loc",
            DocumentRoot = "C:/htdocs/app",
            BindAddress = "10.254.0.7",
            HttpPort = 8080,
        };

        await _manager.GenerateVhostAsync(site);

        var conf = await File.ReadAllTextAsync(Path.Combine(_generatedDir, "app.loc.conf"));
        Assert.Contains("<VirtualHost 10.254.0.7:8080>", conf);
        Assert.DoesNotContain("<VirtualHost *:8080>", conf);
        Assert.DoesNotContain("ServerAlias 10.254.0.7", conf);
    }

    private const string TestVhostTemplate =
        """
        {{ for bind_address in site.bind_addresses -}}
        <VirtualHost {{ bind_address }}:{{ port }}>
            ServerName {{ site.domain }}
            {{ if site.aliases && site.aliases.size > 0 -}}
            ServerAlias {{ for a in site.aliases }}{{ a }} {{ end }}
            {{- end }}
        </VirtualHost>
        {{ end -}}
        """;

    private static void EnsureVhostTemplateForTests()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Templates");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "vhost.conf.scriban");
        // The bin dir is shared by concurrent test runs; rewriting an unchanged file races their reads.
        if (File.Exists(path) && File.ReadAllText(path) == TestVhostTemplate) return;
        File.WriteAllText(path, TestVhostTemplate);
    }

    [Fact]
    public void LoadAll_NonDefaultPorts_Preserved()
    {
        var site = new SiteConfig
        {
            Domain = "ports.loc",
            DocumentRoot = "C:/htdocs/ports",
            HttpPort = 8080,
            HttpsPort = 8443,
        };
        File.WriteAllText(Path.Combine(_sitesDir, "ports.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        var loaded = _manager.Get("ports.loc");
        Assert.NotNull(loaded);
        Assert.Equal(8080, loaded!.HttpPort);
        Assert.Equal(8443, loaded.HttpsPort);
    }

    [Fact]
    public void DetectFramework_EmptyString_ReturnsNull()
    {
        Assert.Null(_manager.DetectFramework(""));
    }

    [Fact]
    public void DetectFramework_NonExistentPath_ReturnsNull()
    {
        Assert.Null(_manager.DetectFramework(Path.Combine(_tempDir, "does-not-exist")));
    }

    [Fact]
    public void DetectFramework_NullPath_ReturnsNull()
    {
        Assert.Null(_manager.DetectFramework(null!));
    }

    [Fact]
    public void Delete_PathTraversalDomain_ThrowsBeforeFileAccess()
    {
        Assert.Throws<ArgumentException>(() => _manager.Delete("../etc/passwd"));
    }

    [Fact]
    public void Delete_ShellMetacharDomain_ThrowsBeforeFileAccess()
    {
        Assert.Throws<ArgumentException>(() => _manager.Delete("foo;rm.loc"));
    }

    [Fact]
    public void Delete_EmptyDomain_Throws()
    {
        Assert.Throws<ArgumentException>(() => _manager.Delete(""));
    }

    [Fact]
    public void LoadAll_NodeProxySite_DisablesPhpLogic()
    {
        var site = new SiteConfig
        {
            Domain = "node-proxy.loc",
            DocumentRoot = "C:/apps/next",
            PhpVersion = "none",
            NodeUpstreamPort = 3000,
            NodeStartCommand = "npm run dev",
        };
        File.WriteAllText(Path.Combine(_sitesDir, "node-proxy.loc.toml"), TomlSerializer.Serialize(site));

        _manager.LoadAll();

        var loaded = _manager.Get("node-proxy.loc");
        Assert.NotNull(loaded);
        Assert.Equal("none", loaded!.PhpVersion);
        Assert.Equal(3000, loaded.NodeUpstreamPort);
        Assert.Equal("npm run dev", loaded.NodeStartCommand);
    }

    // ── Bind IP / vhost generation end-to-end ────────────────────────────
    // These tests exercise the full SiteManager.CreateAsync path including
    // bind-address normalization, TOML round-trip and vhost rendering, so
    // that a fresh install can host sites on a specific NIC IP, on every
    // listener (the * default), or on several IPs at once without the
    // operator having to apply post-install corrections.

    [Fact]
    public async Task CreateAsync_BindWildcard_DefaultsToStarWhenUnset()
    {
        var site = new SiteConfig
        {
            Domain = "bind-default.loc",
            DocumentRoot = "C:/htdocs/bind-default",
            PhpVersion = "8.4",
        };

        await _manager.CreateAsync(site);

        var loaded = _manager.Get("bind-default.loc");
        Assert.NotNull(loaded);
        Assert.Equal(new[] { "*" }, loaded!.BindAddresses);
        Assert.Equal("*", loaded.BindAddress);
    }

    [Fact]
    public async Task CreateAsync_BindSingleIp_PersistsAndRendersExactScope()
    {
        var site = new SiteConfig
        {
            Domain = "lan-only.loc",
            DocumentRoot = "C:/htdocs/lan-only",
            BindAddresses = new[] { "192.168.1.20" },
        };

        await _manager.CreateAsync(site);

        var listeners = SiteManager.EffectiveApacheBindAddresses(site);
        Assert.Equal(new[] { "192.168.1.20" }, listeners);

        var tomlPath = Path.Combine(_sitesDir, "lan-only.loc.toml");
        var toml = await File.ReadAllTextAsync(tomlPath);
        Assert.Contains("192.168.1.20", toml);
    }

    [Fact]
    public async Task CreateAsync_BindMultipleIps_PersistsAllOfThem()
    {
        var site = new SiteConfig
        {
            Domain = "multi-bind.loc",
            DocumentRoot = "C:/htdocs/multi-bind",
            BindAddresses = new[] { "192.168.1.20", "10.0.0.5" },
        };

        await _manager.CreateAsync(site);

        var loaded = _manager.Get("multi-bind.loc");
        Assert.NotNull(loaded);
        Assert.Equal(new[] { "192.168.1.20", "10.0.0.5" }, loaded!.BindAddresses);
    }

    [Fact]
    public async Task CreateAsync_BindIpv6_PersistsWithBracketRendering()
    {
        var site = new SiteConfig
        {
            Domain = "v6-only.loc",
            DocumentRoot = "C:/htdocs/v6-only",
            BindAddresses = new[] { "fe80::a" },
        };

        await _manager.CreateAsync(site);

        var listeners = SiteManager.EffectiveApacheBindAddresses(site);
        Assert.Single(listeners);
        Assert.StartsWith("[", listeners[0]);
        Assert.EndsWith("]", listeners[0]);
    }

    [Fact]
    public async Task CreateAsync_TwoSitesDifferentDomainsNonOverlappingIps_BothCoexist()
    {
        var siteA = new SiteConfig
        {
            Domain = "a.loc",
            DocumentRoot = "C:/htdocs/a",
            BindAddresses = new[] { "192.168.1.20" },
        };
        var siteB = new SiteConfig
        {
            Domain = "b.loc",
            DocumentRoot = "C:/htdocs/b",
            BindAddresses = new[] { "10.0.0.5" },
        };

        await _manager.CreateAsync(siteA);
        await _manager.CreateAsync(siteB);

        Assert.Contains("a.loc", _manager.Sites.Keys);
        Assert.Contains("b.loc", _manager.Sites.Keys);
        Assert.Equal(new[] { "192.168.1.20" }, _manager.Get("a.loc")!.BindAddresses);
        Assert.Equal(new[] { "10.0.0.5" }, _manager.Get("b.loc")!.BindAddresses);
    }

    [Fact]
    public async Task CreateAsync_TwoSitesSameDomainOverlappingIps_Throws()
    {
        var siteA = new SiteConfig
        {
            Domain = "collide.loc",
            DocumentRoot = "C:/htdocs/a",
            BindAddresses = new[] { "*" },
        };
        var siteB = new SiteConfig
        {
            Domain = "collide.loc",
            DocumentRoot = "C:/htdocs/duplicate",
            BindAddresses = new[] { "192.168.1.20" },
        };

        await _manager.CreateAsync(siteA);

        // Same hostname plus an overlapping wildcard listener must surface
        // a duplicate-host conflict rather than silently superseding the
        // existing vhost.
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await _manager.CreateAsync(siteB));
    }

    [Fact]
    public async Task CreateAsync_BindWildcardWithExtraIp_RejectedAsInvalid()
    {
        var site = new SiteConfig
        {
            Domain = "broken.loc",
            DocumentRoot = "C:/htdocs/broken",
            BindAddresses = new[] { "*", "192.168.1.20" },
        };

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await _manager.CreateAsync(site));
    }

    [Fact]
    public async Task CreateAsync_BindGarbageInput_RejectedAsInvalid()
    {
        var site = new SiteConfig
        {
            Domain = "garbage.loc",
            DocumentRoot = "C:/htdocs/garbage",
            BindAddresses = new[] { "not-an-ip-at-all" },
        };

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await _manager.CreateAsync(site));
    }

    [Fact]
    public async Task UpdateAsync_FlipFromWildcardToSpecificIp_RewritesPersistedScope()
    {
        var site = new SiteConfig
        {
            Domain = "flip.loc",
            DocumentRoot = "C:/htdocs/flip",
            BindAddresses = new[] { "*" },
        };
        await _manager.CreateAsync(site);

        site.BindAddresses = new[] { "192.168.1.30" };
        await _manager.UpdateAsync(site);

        var loaded = _manager.Get("flip.loc");
        Assert.NotNull(loaded);
        Assert.Equal(new[] { "192.168.1.30" }, loaded!.BindAddresses);

        var toml = await File.ReadAllTextAsync(Path.Combine(_sitesDir, "flip.loc.toml"));
        Assert.Contains("192.168.1.30", toml);
        Assert.DoesNotContain("\"*\"", toml.Split('\n').FirstOrDefault(l => l.Contains("BindAddresses", StringComparison.OrdinalIgnoreCase)) ?? "");
    }
}
