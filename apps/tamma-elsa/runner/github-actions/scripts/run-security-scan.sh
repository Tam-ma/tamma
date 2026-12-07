#!/usr/bin/env bash
# tamma-runner-version: 1.15.0
#
# Tamma runner — security scan (task=security-scan).
#
# A deterministic scan of the pull request branch. No model runs here and no
# agent key is in this step's environment. It writes
#   .tamma/security-scan.json   {status, scanners[], findings[], truncated}
#   .tamma/agent.log            what ran (never a secret, never scanner output)
#   .tamma/tokens               0
#   .tamma/agent-version        this scan's version
#   .tamma/agent-error.txt      one-line reason, ONLY when no report was written
# collect-results.sh copies the report into result.json as `security_scan`.
#
# Scanners
#   secrets        gitleaks over the commits the branch adds
#   dependencies   the platform's dependency review of the packages the branch
#                  changes, npm audit for each package-lock.json, and
#                  dotnet list package --vulnerable for .NET projects
#   sast           semgrep, when it is installed on the runner
#
# Each scanner reports `ran`, `unavailable` (with the reason) or
# `not_applicable` (nothing for it to scan). A scanner that could not run is
# never reported as clean. Tamma decides pass / block / unavailable from this
# report; the `status` written here is only a summary for people reading the run.
#
# What blocks: a finding of severity high or critical that the branch adds.
# npm, dotnet and semgrep findings that the base branch already has, in the
# same file, are reported with `preexisting: true` and do not block.
#
# The branch under scan is untrusted, and this script is not the branch's copy:
# the workflow takes it from the ref the run was dispatched on (the base
# branch). Nothing the branch carries configures a scanner:
#   gitleaks  rules and ignore file from the base branch; inline
#             `gitleaks:allow` comments ignored
#   npm       audits copies of the lockfiles in an empty directory, against
#             the public registry (or the repo variable
#             TAMMA_SCAN_NPM_REGISTRY), with no .npmrc
#   semgrep   scans copies of the changed files, with the base branch's
#             .semgrepignore (or none) and inline `nosemgrep` comments ignored
#   dotnet    OFF unless the repo variable TAMMA_SCAN_DOTNET is true:
#             `dotnet restore` runs code from the branch's project files. When
#             on, it runs without the token and without the Actions command
#             files, but it still runs as this job's user and could tamper
#             with the scan. Turn it on only for branches you trust.
# The report names the commit that was scanned (`head_sha`); Tamma uses it only
# while the branch is still at that commit.
#
# Exit codes: 0 a report was written (even a blocking one) · 64 precondition ·
# 70 no report could be written.

set -uo pipefail

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
LOG="${TAMMA_DIR}/agent.log"
REPORT="${TAMMA_DIR}/security-scan.json"
mkdir -p "$TAMMA_DIR"
: > "$LOG"
rm -f "$REPORT" "${TAMMA_DIR}/agent-error.txt"
echo 0 > "${TAMMA_DIR}/tokens"
echo "tamma-scan 1.2.0" > "${TAMMA_DIR}/agent-version"

fail() {
  printf '%s\n' "$2" > "${TAMMA_DIR}/agent-error.txt"
  printf '%s\n' "$2" >> "$LOG"
  echo "::error::$2"
  exit "$1"
}

note() { printf '%s\n' "$1" >> "$LOG"; }

command -v jq >/dev/null 2>&1 || fail 70 "A security scan needs jq on the runner."
command -v git >/dev/null 2>&1 || fail 70 "A security scan needs git on the runner."
git rev-parse --git-dir >/dev/null 2>&1 || fail 64 "The security scan must run inside the repository checkout."

WORK="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-scan.XXXXXX")" || fail 70 "Could not create a work directory for the scan."
SCANNERS="${WORK}/scanners.jsonl"
FINDINGS="${WORK}/findings.jsonl"
: > "$SCANNERS"
: > "$FINDINGS"

cleanup() {
  git worktree remove --force "${WORK:?}/base" >/dev/null 2>&1
  rm -rf "${WORK:?}"
  git worktree prune >/dev/null 2>&1
}
trap cleanup EXIT

MAX_FINDINGS=500
MAX_TARGETS=20
SCAN_TIMEOUT="${TAMMA_SCAN_STEP_TIMEOUT_SECONDS:-600}"
case "$SCAN_TIMEOUT" in (''|*[!0-9]*) SCAN_TIMEOUT=600 ;; esac

# bounded <cmd...>: run with the per-scanner time limit when `timeout` exists.
# <cmd> must be a program, never a shell function: `timeout` cannot run one.
bounded() {
  if command -v timeout >/dev/null 2>&1; then timeout "$SCAN_TIMEOUT" "$@"; else "$@"; fi
}

# scanner <name> <kind> <status> [reason]
scanner() {
  jq -nc --arg name "$1" --arg kind "$2" --arg status "$3" --arg reason "${4:-}" \
    '{name: $name, kind: $kind, status: $status, reason: (if $reason == "" then null else $reason end)}' >> "$SCANNERS"
  note "scanner $1 ($2): $3${4:+ — $4}"
}

# ── Base ───────────────────────────────────────────────────────────────────
BASE_BRANCH="main"
if [ -s "${TAMMA_DIR}/plan.json" ]; then
  BASE_BRANCH="$(jq -r '.baseBranch // "main"' "${TAMMA_DIR}/plan.json" 2>/dev/null || echo main)"
fi
[ -n "$BASE_BRANCH" ] || BASE_BRANCH="main"
if ! git rev-parse --verify --quiet "origin/${BASE_BRANCH}^{commit}" >/dev/null; then
  git fetch --no-tags origin "$BASE_BRANCH" >/dev/null 2>&1 || true
fi
git rev-parse --verify --quiet "origin/${BASE_BRANCH}^{commit}" >/dev/null \
  || fail 70 "The security scan cannot find the base branch origin/${BASE_BRANCH}, so it cannot tell what the branch adds."
MERGE_BASE="$(git merge-base "origin/${BASE_BRANCH}" HEAD 2>/dev/null || true)"
[ -n "$MERGE_BASE" ] || fail 70 "The branch shares no history with origin/${BASE_BRANCH}, so the scan cannot tell what the branch adds."
HEAD_SHA="$(git rev-parse HEAD)"
note "security scan of ${MERGE_BASE:0:12}..${HEAD_SHA:0:12} (base ${BASE_BRANCH})"

# mark_preexisting <head.jsonl> <base.jsonl>: a head finding is "preexisting"
# when the base has the same finding (file, package, rule, title). It is counted:
# if the base has it once and the head twice, the second one is new. A finding
# in a file the base does not have is always new.
mark_preexisting() {
  jq -c -n --slurpfile head "$1" --slurpfile base "$2" '
    def key: [.file, .package, .rule, .title] | map((. // "") | tostring) | join("\u0001");
    ($base | map(key) | group_by(.) | map({(.[0]): length}) | add // {}) as $have
    | foreach $head[] as $f ({seen: {}};
        ($f | key) as $k
        | .seen[$k] = ((.seen[$k] // 0) + 1)
        | .out = ($f + {preexisting: (.seen[$k] <= ($have[$k] // 0))});
        .out)'
}

# capped_list <all-file> <out-file> <cap>: the first <cap> lines. Returns 1
# when lines were cut, so the caller reports the scanner as not having covered
# everything instead of reporting a partial scan as a clean one.
capped_list() {
  head -n "$3" "$1" > "$2"
  [ "$(wc -l < "$1" | tr -dc '0-9')" -le "$3" ]
}

# ── Secrets: gitleaks ──────────────────────────────────────────────────────
GITLEAKS_VERSION="${TAMMA_GITLEAKS_VERSION:-8.30.1}"
GITLEAKS_PINNED_VERSION="8.30.1"
GITLEAKS_SHA_X64="551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb"
GITLEAKS_SHA_ARM64="e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080"

sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1
  elif command -v shasum >/dev/null 2>&1; then shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

# install_gitleaks: sets GITLEAKS_BIN, or GITLEAKS_WHY when it cannot.
GITLEAKS_BIN=""
GITLEAKS_WHY=""
install_gitleaks() {
  if command -v gitleaks >/dev/null 2>&1; then GITLEAKS_BIN="$(command -v gitleaks)"; return; fi
  if [ "${TAMMA_SCAN_NO_DOWNLOAD:-false}" = "true" ]; then
    GITLEAKS_WHY="gitleaks is not installed and downloads are turned off"; return
  fi
  [ "$(uname -s)" = "Linux" ] || { GITLEAKS_WHY="gitleaks is not installed on this runner"; return; }
  local arch expected asset url
  case "$(uname -m)" in
    x86_64|amd64) arch="x64"; expected="$GITLEAKS_SHA_X64" ;;
    aarch64|arm64) arch="arm64"; expected="$GITLEAKS_SHA_ARM64" ;;
    *) GITLEAKS_WHY="gitleaks is not installed and has no build for this runner's CPU"; return ;;
  esac
  command -v curl >/dev/null 2>&1 || { GITLEAKS_WHY="gitleaks is not installed and curl is missing"; return; }
  asset="gitleaks_${GITLEAKS_VERSION}_linux_${arch}.tar.gz"
  url="https://github.com/gitleaks/gitleaks/releases/download/v${GITLEAKS_VERSION}"
  mkdir -p "${WORK}/bin"
  curl -fsSL --retry 2 --max-time 120 -o "${WORK}/${asset}" "${url}/${asset}" 2>/dev/null \
    || { GITLEAKS_WHY="gitleaks ${GITLEAKS_VERSION} could not be downloaded"; return; }
  if [ "$GITLEAKS_VERSION" != "$GITLEAKS_PINNED_VERSION" ]; then
    # A version chosen with TAMMA_GITLEAKS_VERSION has no pinned digest here; it
    # is checked against the checksum list published with that release.
    expected="$(curl -fsSL --retry 2 --max-time 60 "${url}/gitleaks_${GITLEAKS_VERSION}_checksums.txt" 2>/dev/null \
      | awk -v f="$asset" '$2 == f { print $1 }')"
  fi
  if [ -z "$expected" ] || [ "$(sha256_of "${WORK}/${asset}")" != "$expected" ]; then
    GITLEAKS_WHY="the gitleaks ${GITLEAKS_VERSION} download failed its checksum"; return
  fi
  tar -xzf "${WORK}/${asset}" -C "${WORK}/bin" gitleaks 2>/dev/null \
    || { GITLEAKS_WHY="the gitleaks ${GITLEAKS_VERSION} archive could not be unpacked"; return; }
  chmod +x "${WORK}/bin/gitleaks"
  GITLEAKS_BIN="${WORK}/bin/gitleaks"
}

scan_secrets() {
  install_gitleaks
  if [ -z "$GITLEAKS_BIN" ]; then scanner gitleaks secrets unavailable "$GITLEAKS_WHY"; return; fi

  # Rules and ignores come from the base branch. With none there, the built-in
  # rules apply and nothing is ignored.
  local config="${WORK}/gitleaks.toml" ignore="${WORK}/.gitleaksignore" out="${WORK}/gitleaks.json"
  git show "${MERGE_BASE}:.gitleaks.toml" > "$config" 2>/dev/null \
    || printf '[extend]\nuseDefault = true\n' > "$config"
  git show "${MERGE_BASE}:.gitleaksignore" > "$ignore" 2>/dev/null || : > "$ignore"

  # Output is discarded: only the report file is read, and only the rule, the
  # file and the line leave this script.
  if ! bounded "$GITLEAKS_BIN" git --no-banner --redact --exit-code 0 --ignore-gitleaks-allow \
      --config "$config" --gitleaks-ignore-path "$ignore" \
      --report-format json --report-path "$out" \
      --log-opts "${MERGE_BASE}..${HEAD_SHA}" . >/dev/null 2>&1; then
    scanner gitleaks secrets unavailable "gitleaks exited with an error"; return
  fi
  if ! jq -e 'type == "array"' "$out" >/dev/null 2>&1; then
    scanner gitleaks secrets unavailable "gitleaks wrote no readable report"; return
  fi
  jq -c '.[] | {
      scanner: "gitleaks", kind: "secrets", severity: "critical",
      rule: ((.RuleID // "") | tostring),
      title: ((.Description // "Secret detected") | tostring | .[0:200]),
      file: ((.File // "") | tostring), line: (.StartLine // null),
      package: null, version: null, url: null, preexisting: false
    }' "$out" >> "$FINDINGS"
  scanner gitleaks secrets ran
}

# ── Dependencies: the platform's dependency review ─────────────────────────
scan_dependency_review() {
  if ! command -v gh >/dev/null 2>&1 || [ -z "${GH_TOKEN:-}" ] || [ -z "${GH_REPO:-}" ]; then
    scanner dependency-review dependencies unavailable "the platform's dependency review is not reachable from this runner"; return
  fi
  local out="${WORK}/dependency-review.json"
  if ! bounded gh api --paginate "repos/${GH_REPO}/dependency-graph/compare/${MERGE_BASE}...${HEAD_SHA}" > "$out" 2>/dev/null \
      || ! jq -e 'type == "array"' "$out" >/dev/null 2>&1; then
    scanner dependency-review dependencies unavailable "the platform's dependency review is not available for this repository (it needs the dependency graph)"; return
  fi
  jq -c '.[] | select(type == "object" and .change_type == "added") | . as $d
    | (.vulnerabilities // [])[] | {
        scanner: "dependency-review", kind: "dependencies",
        severity: ((.severity // "") | tostring | ascii_downcase),
        rule: ((.advisory_ghsa_id // "") | tostring),
        title: ((.advisory_summary // "Vulnerable dependency") | tostring | .[0:200]),
        file: (($d.manifest // "") | tostring), line: null,
        package: (($d.name // "") | tostring), version: (($d.version // "") | tostring),
        url: (.advisory_url // null), preexisting: false
      }' "$out" >> "$FINDINGS"
  scanner dependency-review dependencies ran
}

# ── Dependencies: npm audit ────────────────────────────────────────────────
NPM_REGISTRY="${TAMMA_SCAN_NPM_REGISTRY:-https://registry.npmjs.org/}"

# npm_audit_at <commit> <lockfile> <out.jsonl>: 0 when the audit answered.
# The lockfile (and its package.json) are copied out of <commit> into an empty
# directory, so the branch's .npmrc is never read, and the registry is fixed: a
# branch cannot point the audit at a server that answers "no vulnerabilities".
npm_audit_at() {
  local commit="$1" lock="$2" out="$3" dir raw="${WORK}/npm-audit.raw.json" box="${WORK}/npm-box"
  dir="$(dirname "$lock")"
  rm -rf "${box:?}"
  mkdir -p "$box"
  : > "${WORK}/empty-npmrc"
  : > "$raw"
  git show "${commit}:${lock}" > "${box}/package-lock.json" 2>/dev/null || return 1
  if ! git show "${commit}:${dir}/package.json" > "${box}/package.json" 2>/dev/null; then
    : > "${box}/package.json"
    printf '{}' > "${box}/package.json"
  fi
  (cd "$box" && NPM_CONFIG_USERCONFIG="${WORK}/empty-npmrc" NPM_CONFIG_GLOBALCONFIG="${WORK}/empty-npmrc" \
      bounded npm audit --package-lock-only --ignore-scripts --json --registry "$NPM_REGISTRY") > "$raw" 2>/dev/null
  jq -e 'type == "object" and (.vulnerabilities | type) == "object"' "$raw" >/dev/null 2>&1 || return 1
  jq -c --arg file "$lock" '.vulnerabilities | to_entries[] | .key as $name | .value as $v
    | ([$v.via[]? | objects] | first) as $advisory | {
        scanner: "npm-audit", kind: "dependencies",
        severity: (($v.severity // "") | tostring | ascii_downcase),
        rule: (($advisory.url // "") | tostring | sub("^.*/"; "")),
        title: (($advisory.title // "Vulnerable dependency") | tostring | .[0:200]),
        file: $file, line: null, package: $name,
        version: (($v.range // "") | tostring | .[0:100]),
        url: ($advisory.url // null)
      }' "$raw" > "$out"
}

scan_npm() {
  local all="${WORK}/npm-locks.all.txt" locks="${WORK}/npm-locks.txt" complete=true
  git ls-files -- 'package-lock.json' '*/package-lock.json' | grep -v '\(^\|/\)node_modules/' > "$all" || true
  if [ ! -s "$all" ]; then scanner npm-audit dependencies not_applicable; return; fi
  capped_list "$all" "$locks" "$MAX_TARGETS" || complete=false
  if ! command -v npm >/dev/null 2>&1; then
    scanner npm-audit dependencies unavailable "npm is not installed on this runner"; return
  fi
  local lock head_out base_out failed=0
  while IFS= read -r lock; do
    head_out="${WORK}/npm-head.jsonl"
    base_out="${WORK}/npm-base.jsonl"
    : > "$base_out"
    if ! npm_audit_at "$HEAD_SHA" "$lock" "$head_out"; then failed=1; continue; fi
    # What the base branch already had in this lockfile does not block this branch.
    if [ -s "$head_out" ] && git cat-file -e "${MERGE_BASE}:${lock}" 2>/dev/null; then
      npm_audit_at "$MERGE_BASE" "$lock" "$base_out" || : > "$base_out"
    fi
    mark_preexisting "$head_out" "$base_out" >> "$FINDINGS"
  done < "$locks"
  if [ "$failed" -eq 1 ]; then
    scanner npm-audit dependencies unavailable "npm audit did not answer for at least one package-lock.json"
  elif [ "$complete" = false ]; then
    scanner npm-audit dependencies unavailable "more than ${MAX_TARGETS} package-lock.json files; only the first ${MAX_TARGETS} were audited"
  else
    scanner npm-audit dependencies ran
  fi
}

# ── Dependencies: dotnet (opt-in) ──────────────────────────────────────────
# `dotnet restore` evaluates the project files, and those can run code. So the
# scan does not do it unless the repo owner turned it on. When it runs, it gets
# no token and none of the Actions command files.
# This is an argument list, not a function: `bounded` hands the command to the
# `timeout` program where there is one (Linux), and a program cannot run a
# shell function. `env` is a program, so the stripped environment survives it.
UNTRUSTED=(env -u GH_TOKEN -u GITHUB_TOKEN -u GH_REPO
  -u GITHUB_ENV -u GITHUB_OUTPUT -u GITHUB_PATH -u GITHUB_STATE -u GITHUB_STEP_SUMMARY
  -u ACTIONS_RUNTIME_TOKEN -u ACTIONS_RUNTIME_URL -u ACTIONS_CACHE_URL -u ACTIONS_RESULTS_URL
  -u ACTIONS_ID_TOKEN_REQUEST_TOKEN -u ACTIONS_ID_TOKEN_REQUEST_URL)

# dotnet_vulnerable <root> <target> <out.jsonl>: 0 when the listing answered.
dotnet_vulnerable() {
  local raw="${WORK}/dotnet.raw.json"
  (cd "$1" && bounded "${UNTRUSTED[@]}" dotnet restore "$2" >/dev/null 2>&1 \
    && bounded "${UNTRUSTED[@]}" dotnet list "$2" package --vulnerable --include-transitive --format json) > "$raw" 2>/dev/null
  jq -e 'type == "object" and (.projects | type) == "array"' "$raw" >/dev/null 2>&1 || return 1
  jq -c --arg file "$2" '[.projects[]?.frameworks[]? | (.topLevelPackages // [])[], (.transitivePackages // [])[]]
    | unique_by([.id, .resolvedVersion]) | .[] | . as $p | ($p.vulnerabilities // [])[] | {
        scanner: "dotnet-vulnerable", kind: "dependencies",
        severity: ((.severity // "") | tostring | ascii_downcase),
        rule: ((.advisoryurl // "") | tostring | sub("^.*/"; "")),
        title: ("Vulnerable package " + (($p.id // "") | tostring)),
        file: $file, line: null,
        package: (($p.id // "") | tostring), version: (($p.resolvedVersion // "") | tostring),
        url: (.advisoryurl // null)
      }' "$raw" > "$3"
}

scan_dotnet() {
  local all="${WORK}/dotnet-targets.all.txt" targets="${WORK}/dotnet-targets.txt" complete=true base_tree=""
  git ls-files -- '*.sln' > "$all" || true
  [ -s "$all" ] || git ls-files -- '*.csproj' '*.fsproj' '*.vbproj' > "$all" || true
  if [ ! -s "$all" ]; then scanner dotnet-vulnerable dependencies not_applicable; return; fi
  if [ "${TAMMA_SCAN_DOTNET:-false}" != "true" ]; then
    scanner dotnet-vulnerable dependencies unavailable "off by default because dotnet restore runs code from the branch; set TAMMA_SCAN_DOTNET=true to turn it on"; return
  fi
  if ! command -v dotnet >/dev/null 2>&1; then
    scanner dotnet-vulnerable dependencies unavailable "the .NET SDK is not installed on this runner"; return
  fi
  capped_list "$all" "$targets" "$MAX_TARGETS" || complete=false
  local target head_out base_out failed=0
  while IFS= read -r target; do
    head_out="${WORK}/dotnet-head.jsonl"
    base_out="${WORK}/dotnet-base.jsonl"
    : > "$base_out"
    if ! dotnet_vulnerable "." "$target" "$head_out"; then failed=1; continue; fi
    if [ -s "$head_out" ] && git cat-file -e "${MERGE_BASE}:${target}" 2>/dev/null; then
      if [ -z "$base_tree" ] && git worktree add --detach "${WORK}/base" "$MERGE_BASE" >/dev/null 2>&1; then
        base_tree="${WORK}/base"
      fi
      if [ -n "$base_tree" ]; then
        dotnet_vulnerable "$base_tree" "$target" "$base_out" || : > "$base_out"
      fi
    fi
    mark_preexisting "$head_out" "$base_out" >> "$FINDINGS"
  done < "$targets"
  if [ "$failed" -eq 1 ]; then
    scanner dotnet-vulnerable dependencies unavailable "dotnet could not restore or list at least one project"
  elif [ "$complete" = false ]; then
    scanner dotnet-vulnerable dependencies unavailable "more than ${MAX_TARGETS} solutions or projects; only the first ${MAX_TARGETS} were checked"
  else
    scanner dotnet-vulnerable dependencies ran
  fi
}

# Lockfiles of ecosystems this script has no scanner for. They are covered only
# when the platform's dependency review ran.
scan_other_ecosystems() {
  local found
  found="$(git ls-files -- 'pnpm-lock.yaml' '*/pnpm-lock.yaml' 'yarn.lock' '*/yarn.lock' \
      'requirements*.txt' '*/requirements*.txt' 'poetry.lock' '*/poetry.lock' 'Pipfile.lock' '*/Pipfile.lock' \
      'uv.lock' '*/uv.lock' 'go.sum' '*/go.sum' 'Cargo.lock' '*/Cargo.lock' 'Gemfile.lock' '*/Gemfile.lock' \
      'composer.lock' '*/composer.lock' 'pom.xml' '*/pom.xml' 'build.gradle' '*/build.gradle' \
      'build.gradle.kts' '*/build.gradle.kts' \
    | grep -v '\(^\|/\)node_modules/' | sed 's|.*/||' | sort -u | head -n 8 | tr '\n' ' ')"
  if [ -n "$found" ]; then
    scanner other-ecosystems dependencies unavailable "no local scanner for: ${found% }"
  fi
}

# ── SAST: semgrep, when installed ──────────────────────────────────────────
MAX_SAST_FILES=2000

# semgrep_at <commit> <files-list> <out.jsonl>: 0 when semgrep answered.
# The changed files are copied out of <commit> into an empty directory. The
# branch's .semgrepignore is not there; the base branch's is, when it has one.
semgrep_at() {
  local commit="$1" list="$2" out="$3" box="${WORK}/semgrep-box" raw="${WORK}/semgrep.raw.json" f
  rm -rf "${box:?}"
  mkdir -p "$box"
  : > "$raw"
  while IFS= read -r f; do
    [ -n "$f" ] || continue
    # A path is copied under the box and nowhere else.
    case "/${f}/" in (//*|*/../*|*/./*) continue ;; esac
    git cat-file -e "${commit}:${f}" 2>/dev/null || continue
    mkdir -p "${box}/$(dirname "$f")"
    git show "${commit}:${f}" > "${box}/${f}" 2>/dev/null || : > "${box}/${f}"
  done < "$list"
  if ! git show "${MERGE_BASE}:.semgrepignore" > "${box}/.semgrepignore" 2>/dev/null; then
    : > "${box}/.semgrepignore"
  fi
  (cd "$box" && bounded semgrep scan --config "${TAMMA_SEMGREP_CONFIG:-p/security-audit}" --json --quiet \
      --metrics=off --disable-nosem --output "$raw" .) >/dev/null 2>&1 || return 1
  jq -e '(.results | type) == "array"' "$raw" >/dev/null 2>&1 || return 1
  jq -c '.results[] | {
      scanner: "semgrep", kind: "sast",
      severity: (((.extra.severity // "") | tostring | ascii_upcase) as $s
        | if $s == "ERROR" or $s == "HIGH" or $s == "CRITICAL" then "high"
          elif $s == "WARNING" or $s == "MEDIUM" then "medium" else "low" end),
      rule: ((.check_id // "") | tostring),
      title: ((.extra.message // "Static analysis finding") | tostring | .[0:200]),
      file: ((.path // "") | tostring | sub("^\\./"; "")), line: (.start.line // null),
      package: null, version: null, url: null
    }' "$raw" > "$out"
}

scan_sast() {
  if ! command -v semgrep >/dev/null 2>&1; then
    scanner semgrep sast unavailable "semgrep is not installed on this runner"; return
  fi
  local all="${WORK}/sast-files.all.txt" files="${WORK}/sast-files.txt" complete=true
  local head_out="${WORK}/semgrep-head.jsonl" base_out="${WORK}/semgrep-base.jsonl"
  git diff --name-only --diff-filter=AM "$MERGE_BASE" "$HEAD_SHA" > "$all" 2>/dev/null || true
  if [ ! -s "$all" ]; then scanner semgrep sast not_applicable; return; fi
  capped_list "$all" "$files" "$MAX_SAST_FILES" || complete=false
  : > "$base_out"
  if ! semgrep_at "$HEAD_SHA" "$files" "$head_out"; then
    scanner semgrep sast unavailable "semgrep exited with an error"; return
  fi
  # What the base branch already had in the same file does not block this branch.
  if [ -s "$head_out" ]; then
    semgrep_at "$MERGE_BASE" "$files" "$base_out" || : > "$base_out"
  fi
  mark_preexisting "$head_out" "$base_out" >> "$FINDINGS"
  if [ "$complete" = false ]; then
    scanner semgrep sast unavailable "more than ${MAX_SAST_FILES} changed files; only the first ${MAX_SAST_FILES} were scanned"
  else
    scanner semgrep sast ran
  fi
}

scan_secrets
scan_dependency_review
scan_npm
scan_dotnet
scan_other_ecosystems
scan_sast

# ── Report ─────────────────────────────────────────────────────────────────
# `status` here is a summary. Tamma recomputes it from the scanners and findings.
jq -n --slurpfile scanners "$SCANNERS" --slurpfile findings "$FINDINGS" --argjson max "$MAX_FINDINGS" \
  --arg head_sha "$HEAD_SHA" '
  def ran($name): any($scanners[]; .name == $name and .status == "ran");
  def missing: .status != "ran" and .status != "not_applicable";
  ($findings | map(select((.preexisting // false) | not)
      | select((.severity == "medium" or .severity == "moderate" or .severity == "low" or .severity == "info") | not))
    | length) as $blocking
  | (any($scanners[]; .kind == "secrets" and .status == "ran") | not) as $no_secrets
  | ((ran("dependency-review") | not)
      and any($scanners[]; .kind == "dependencies" and .name != "dependency-review" and missing)) as $no_deps
  | {
      status: (if $blocking > 0 then "blocked" elif $no_secrets or $no_deps then "unavailable" else "passed" end),
      head_sha: $head_sha,
      scanners: $scanners,
      findings: ($findings | sort_by(.preexisting // false) | .[0:$max]),
      truncated: (($findings | length) > $max)
    }' > "${REPORT}.tmp" 2>/dev/null
if [ ! -s "${REPORT}.tmp" ]; then
  rm -f "${REPORT}.tmp"
  fail 70 "The security scan could not assemble its report."
fi
mv "${REPORT}.tmp" "$REPORT"

note "security scan status: $(jq -r '.status' "$REPORT"), findings: $(jq -r '.findings | length' "$REPORT")"
echo "Security scan finished: $(jq -r '.status' "$REPORT")."
