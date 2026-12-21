using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Security;

namespace Tamma.Core.Tests.Security;

/// <summary>
/// The shared secret-path list (secret-paths.v1.json). Same cases as Tamma Desktop's
/// <c>tamma-sensitive-paths</c> crate, so both sides agree on what blocks a commit.
/// </summary>
[TestFixture]
public class SecretPathsTests
{
    [TestCase(".env")]
    [TestCase("app/.env")]
    [TestCase(".env.local")]
    [TestCase(".env.production")]
    [TestCase("config/prod.env")]
    [TestCase(".envrc")]
    [TestCase("certs/server.pem")]
    [TestCase("tls/private.KEY")]
    [TestCase("store.p12")]
    [TestCase("store.pfx")]
    [TestCase("android/release.jks")]
    [TestCase("app.keystore")]
    [TestCase("vault.kdbx")]
    [TestCase("db.secret")]
    [TestCase("id_rsa")]
    [TestCase("home/id_ed25519")]
    [TestCase("service-account-prod.json")]
    [TestCase("credentials.json")]
    [TestCase("credentials")]
    [TestCase(".npmrc")]
    [TestCase(".pypirc")]
    [TestCase(".netrc")]
    [TestCase(".git-credentials")]
    [TestCase("config/master.key")]
    [TestCase("secrets.yaml")]
    [TestCase("kubeconfig")]
    [TestCase(".ssh/known_hosts")]
    [TestCase("home/.aws/config")]
    [TestCase(".gnupg/pubring.kbx")]
    [TestCase(".docker/config.json")]
    [TestCase(".kube/config")]
    [TestCase(".config/gcloud/application_default_credentials.json")]
    [TestCase(".config/gh/hosts.yml")]
    [TestCase(@"windows\path\.env")]
    public void IsSecret_true(string path) => SecretPaths.IsSecret(path).Should().BeTrue();

    [TestCase(".env.example")]
    [TestCase(".env.sample")]
    [TestCase("app/.env.template")]
    [TestCase("id_rsa.pub")]
    [TestCase("keys/deploy.pub")]
    [TestCase("src/main.rs")]
    [TestCase("README.md")]
    [TestCase("package.json")]
    [TestCase("environment.ts")]
    [TestCase("keys.ts")]
    [TestCase(".docker/Dockerfile")]
    [TestCase(".config/other/hosts.yml.bak")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void IsSecret_false(string? path) => SecretPaths.IsSecret(path).Should().BeFalse();

    [Test]
    public void CountSecrets_counts_only_secret_paths()
        => SecretPaths.CountSecrets(new[] { "src/a.cs", ".env", "certs/x.pem", ".env.example" }).Should().Be(2);

    [Test]
    public void GitignoreLines_come_from_the_spec()
        => SecretPaths.GitignoreLines.Should().Contain(new[] { ".env", "*.pem", "!.env.example", "!*.pub" });

    [Test]
    public void The_runner_list_is_the_same_file_as_the_core_list()
    {
        // The GitHub Actions runner's guard reads its own copy; both must name the same files.
        var root = TestContext.CurrentContext.TestDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Tamma.sln")))
            root = Path.GetDirectoryName(root);
        root.Should().NotBeNull("the apps/tamma-elsa root holds Tamma.sln");

        var core = File.ReadAllText(Path.Combine(root!, "src", "Tamma.Core", "Security", "Spec", "secret-paths.v1.json"));
        var runner = File.ReadAllText(Path.Combine(root!, "runner", "github-actions", "scripts", "secret-paths.v1.json"));

        runner.ReplaceLineEndings().Should().Be(core.ReplaceLineEndings());
    }
}
