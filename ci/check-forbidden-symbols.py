"""Scan working-tree sources using one file inventory on every CI platform."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys

patterns = [line.strip() for line in Path("ci/forbidden-symbols.txt").read_text().splitlines()
            if line.strip() and not line.lstrip().startswith("#")]
secrets = re.compile("|".join(patterns)) if patterns else None
symbols = re.compile(
    r"\b(TammaMode|ITammaModeProvider|TammaModeProvider|SingleUser|SoleUserProvider|"
    r"EnsurePersonalTenantMiddleware|NullBillingProvider|NullBillingModeTagger|"
    r"NullQuotaService|DeploymentMode|SingleUserPlatformOptions)\b"
)
selector = re.compile(
    r"\b(?:tamma(?::|__|_)(?:mode\b|single_?user(?=\b|__))|"
    r"(?:tamma_)?deployment(?::|__|_)?mode\b)", re.I
)
legacy_config = re.compile(r"\bsingle[-_]user\b", re.I)
# Exact read-only compatibility statements from the pinned offline export contract
# and the host's refusal of unsupported deployment settings.
compat = {
    "src/Tamma.Api/Services/LocalExport/EfLocalExportSource.cs":
        {'var configured = configuration["Tamma:SingleUser:OwnerUserId"];'},
    "src/Tamma.Api/Services/LocalExport/LocalExportCommand.cs":
        {'var legacyMode = configuration["Tamma:Mode"]?.Trim().ToLowerInvariant();'},
    "src/Tamma.Api/Services/LocalExport/LocalExportModels.cs":
        {'[JsonPropertyName("deploymentMode")]'},
    "src/Tamma.Api/Infrastructure/SaasStartupConfiguration.cs": {
        'var legacy = configuration["Tamma:Mode"];',
        'throw new InvalidOperationException("Tamma:Mode is unsupported. Run tamma export-local to migrate to TammaDesktop.");'
    }
}
exceptions = {Path("apps/tamma-elsa") / k: v for k, v in compat.items()}
paths = subprocess.check_output([
    "git", "ls-files", "-co", "--exclude-standard", "-z", "--",
    "apps", "packages", "docker", "database", ".github/workflows", ".github/scripts", ".github/actions", "scripts",
    "install.*", "Dockerfile*", "*compose*.yml", "*compose*.yaml", ".env*",
])
failed = False
for raw in paths.split(b"\0"):
    if not raw:
        continue
    p = Path(os.fsdecode(raw))
    if (p.suffix == ".md" or {"tests", "__tests__", "node_modules"}.intersection(p.parts)
            or ".test." in p.name or ".spec." in p.name or p.is_symlink() or not p.exists()):
        continue
    data = p.read_bytes()
    if b"\0" in data:
        continue
    scan_secrets = (p.parts[0] in {"apps", "packages"}
                    and not {"Migrations", "keys"}.intersection(p.parts)
                    and ".fixture." not in p.name and not p.match("docker-compose*.yml")
                    and p.name not in {"SystemSanitizationRules.cs", "CredentialRedactor.cs",
                                       "CredentialRedactorTests.cs", "common-passwords.txt", "config.ts"})
    deployment = (p.suffix in {".json", ".yaml", ".yml", ".env", ".toml"}
                  or "Dockerfile" in p.name or p.name.startswith(".env"))
    content = data.decode("utf-8-sig", errors="replace")
    if p.match("appsettings*.json"):
        # ASP.NET accepts comments and trailing commas. Preserve quoted strings
        # while stripping those extensions before inspecting section names.
        json_tokens = r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*.*?\*/'
        settings = re.sub(json_tokens, lambda m: m[0] if m[0].startswith('"') else "",
                          content, flags=re.S)
        settings = re.sub(r'("(?:\\.|[^"\\])*")|,(?=\s*[}\]])', lambda m: m[1] or "", settings)
        config = json.loads(settings)
        for section, value in config.items():
            if (section.casefold() in {"tamma", "deployment"} and isinstance(value, dict)
                    and any(key.casefold() == "mode" for key in value)):
                print(f"{p}: forbidden nested {section}:Mode setting", file=sys.stderr)
                failed = True
    for number, line in enumerate(content.splitlines(), 1):
        if ((scan_secrets and secrets and secrets.search(line)) or
                (line.strip() not in exceptions.get(p, ()) and
                 (symbols.search(line) or selector.search(line) or (deployment and legacy_config.search(line))))):
            print(f"{p}:{number}: forbidden symbol or setting", file=sys.stderr)
            failed = True
if failed:
    sys.exit(1)
print("check-forbidden-symbols: OK")
