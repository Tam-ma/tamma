"""Run the public guard against tracked and newly created deployment files."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

CI = Path(__file__).resolve().parent


class GateTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        subprocess.run(["git", "init", "-q", self.root], check=True)
        (self.root / "ci").mkdir()
        for name in ("check-forbidden-symbols.sh", "check-forbidden-symbols.py", "forbidden-symbols.txt"):
            shutil.copy(CI / name, self.root / "ci")

    def put(self, path, contents):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(contents)

    def scan(self):
        return subprocess.run(["bash", "ci/check-forbidden-symbols.sh"], cwd=self.root,
                              text=True, capture_output=True)

    def test_source_and_deployment(self):
        names = ("TammaMode ITammaModeProvider TammaModeProvider SingleUser SoleUserProvider "
                 "EnsurePersonalTenantMiddleware NullBillingProvider NullBillingModeTagger "
                 "NullQuotaService DeploymentMode SingleUserPlatformOptions").split()
        for i, name in enumerate(names):
            self.put(f"apps/api/Sample{i}.cs", f"class {name} {{}}")
        deployment = {
            "apps/api/.env": "Tamma__SingleUser__OwnerUserId=test",
            "docker/Dockerfile.api": "ENV Tamma__Mode=saas",
            ".github/workflows/release.yml": "TAMMA_MODE: single-user",
            "apps/api/docker-compose.yml": "DeploymentMode: dev",
            "packages/dashboard/config.ts": "export const setting = 'SingleUser';",
            "apps/api/appsettings.json": '{"Tamma":{"Mode":"single-user"}}',
        }
        for path, line in deployment.items():
            self.put(path, line)
        result = self.scan()
        self.assertEqual(result.returncode, 1, result.stderr)
        for path in [*(f"apps/api/Sample{i}.cs" for i in range(len(names))), *deployment]:
            self.assertIn(path + ":1:", result.stderr)

    def test_secret_rules_survive_deployment_rule_exceptions(self):
        secret = "sk_" + "live_" + "testcanary"
        self.put("apps/api/Production.cs", secret)
        self.put("apps/api/docker-compose.yml", secret)
        result = self.scan()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("apps/api/Production.cs:1:", result.stderr)
        self.assertNotIn("docker-compose.yml", result.stderr)
        self.assertNotIn(secret, result.stderr)

    def test_nested_selector_with_supported_value(self):
        self.put("apps/api/appsettings.Production.json",
                 '{"Tamma": { /* old selector */ "Other": {}, "mode": "saas", }, }')
        result = self.scan()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("forbidden nested Tamma:Mode", result.stderr)

    def test_archived_history(self):
        self.put("apps/api/tests/fixtures/event.json", '{"mode":"single-user"}')
        self.put("docs/history.md", "DeploymentMode")
        self.put("apps/api/README.md", "SingleUser")
        self.put("apps/api/Config.cs", "class SingleUserNameValidator {}")
        result = self.scan()
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_unreadable_rule_set_fails_closed(self):
        (self.root / "ci/forbidden-symbols.txt").unlink()
        self.assertNotEqual(self.scan().returncode, 0)


if __name__ == "__main__":
    unittest.main()
