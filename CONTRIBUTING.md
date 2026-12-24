# Contributing

Update the [public API declarations](#public-api-review-and-deprecation) alongside
each API change. Build both supported frameworks and run `Respire.PublicApi.Tests` to check
the API and deprecation policy.

## Blame and the Curb reformat

GitHub's blame view automatically skips the Curb formatting commit listed in
`.git-blame-ignore-revs`. Run this command once from the repository root to skip
the same commit in local `git blame` output.

```sh
git config blame.ignoreRevsFile .git-blame-ignore-revs
```

## Build diagnostics

Builds enforce missing braces, performance rules, and public API baselines. Advisory C#
style diagnostics from the shared EditorConfig profile appear in editors. To report them
as warnings during a clean style audit, run the following from the repository root.

```sh
dotnet build src/Respire/Respire.csproj -c Release -f net11.0 -t:Rebuild -p:RespireReportStyleWarnings=true
```

## Public API review and deprecation

Every shipping library package has a checked-in public API baseline in
`src/<package>/PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`. Both net10.0 and net11.0
check the same baseline: the packages expose the same public surface on both frameworks.
These baselines were seeded from the pre-2.0 API; the filename does not declare a stable release.
The PublicApiAnalyzers package checks signatures, including nullable annotations, during normal
builds. Adding, changing, or removing an API without updating its declaration fails the build.
The Modular Pipeline CI workflow builds all packages and frameworks with these checks enabled.

For contributors:

- Add new declarations to `PublicAPI.Unshipped.txt` using the analyzer's **Declare public API**
  code fix. Review the diff alongside the implementation.
- Keep shipped declarations. For an intentional removal, add `*REMOVED*` followed by the old
  declaration to the unshipped file. A changed signature is a removal plus an addition.
- Build both target frameworks before submitting the change. API baselines make changes visible
  for review; they do not authorize a breaking change. After 2.0, preserve compatibility or plan
  the removal for a major release.
- At release time, merge accepted unshipped declarations into the shipped baseline, applying
  removal markers, and reset the unshipped file to `#nullable enable`.
- Do not add a member to an interface that shipped in the package validation baseline
  (`PackageValidationBaselineVersion`) outside a breaking-change milestone. Put the new members on a separate optional capability
  interface that the built-in implementation also implements, and document that callers check for
  it, as `IRespireKeyScanPageCommands` does for `IRespireKeyCommands`. Package validation rejects
  the added member with `CP0006`.

Deprecations are allowed, including after 2.0. An `[Obsolete]` attribute must provide a nonempty
`DiagnosticId` and an HTTPS `UrlFormat` containing `{0}` (the diagnostic ID), pointing to a published
migration note. The note should explain the replacement and migration steps. CI runs
`Respire.PublicApi.Tests` on net10.0 and net11.0 to check exported public types and members in every
shipping assembly. Its project references and expected assembly manifest come from
`RespirePackageProjects` in `Directory.Build.props`, plus `Respire.Analyzers`, which ships inside
the core package rather than as its own package; a missing assembly fails validation.
The compiler's required-member compatibility marker is excluded; authored deprecations on
constructors with required members still need migration metadata.
These checks make no network requests; reviewers verify that the migration note exists.

Packing also runs SDK package validation; see [Validate the package](#validate-the-package).

## Log event IDs

Every shipping package logs only through source-generated `[LoggerMessage]` methods with explicit,
unique event IDs. When you add, rename, or change the level of one, update its row in
`website/docs/integrations/log-events.md` and run `LoggingCatalogTests` in `Respire.Tests`,
which compares the catalog with the source of every package. Run it even when your change is in
another package's project: a package's own tests do not check the catalog. For a focused run,
use `-p:RespireTestFilter=LoggingCatalogTests.cs|CommandRouteOwnership.cs` and
`--treenode-filter '/*/*/LoggingCatalogTests/*'` as described below.

## Documentation code blocks

CI compiles every C# fence in the READMEs, `website/docs` and `docs` against the packed
packages. When you add or change one, pack the packages and run
`scripts/Verify-DocSnippets.ps1 -PackagesPath <folder> -Version <version> -UseAgentGuard`.
Snippets run as statements with `builder` in scope; declare the types and helpers a snippet
uses after its statements, with the `doc-test-tail-declaration` directive described at the
top of the script. Put `<!-- doc-test-declaration -->` before a fence that contains only type
declarations; without it the snippet fails to compile.

## Running affected tests

Use [TUnit Impact](https://tunit.dev/docs/execution/impact.md) from a trusted checkout with
both SDKs installed. Fetch the base branch and its history first. From the repository root:

```bash
git fetch origin main
dotnet restore Respire.slnx -p:Configuration=Release
dotnet build tests/Respire.Pipeline.Tests -f net11.0 -c Release --no-restore
host=tests/Respire.Pipeline.Tests/bin/Release/net11.0/Respire.Pipeline.Tests.dll
dotnet "$host" impact --action validate
dotnet "$host" impact --action explain --configuration Release --base origin/main
dotnet "$host" impact --action deploy --configuration Release --base origin/main --json
```

Use `--base HEAD` for uncommitted edits. Impact includes untracked files. Keep reports outside
the checkout. The last command lists affected regression workflows without deploying anything.
For a single TUnit suite, preview the matching tests, then remove `--list-tests` to run them:

```bash
TUNIT_DISABLE_HTML_REPORTER=true dotnet test --project tests/Respire.Gcp.Tests \
  -f net11.0 -c Release --impact --base origin/main --impact-explain --list-tests
```

Use `--impact-shadow` instead of `--list-tests` to run the whole project and check for missed
failures. Add a tree filter to compare just that shard. Docker is required for container
tests. Build the Aspire API and AppHost in the same configuration before running the Aspire
integration host. The xUnit VectorData conformance suite participates at project level only.

PR CI evaluates the merge result against the event's base SHA. The **Select test projects**
summary lists jobs and build roots. The conservative plan follows project references, linked
sources and evaluated inputs across target frameworks. It keeps complete selected suites,
including both protocols, listener isolation, test minima and image variants.
Changes confined to the regression workflow or its private scripts run every regression
suite. Selected suites share one job per operating system. A source audit can run alongside them as three separate test classes.
Shared filters and test minima still select the regular suites that consume them.
Unmapped files can trigger a full plan. Invalid plans fail CI. The nightly run on main and
manual dispatches run all suites, including the regression suites. The Modular
Pipeline still builds every package and checks the pipeline, templates and documentation.

For a new dependency read at runtime, add a `RepositoryInput` item or link the projects,
files and test hosts in `tunit.impact.json`. Keep Aspire links explicit when a project is
launched by path. CI reads active components from the same project plan to select regression
suites. Link each deployment component to its test host so it appears in that plan. Register new hosts in the relevant solution filter
or job in `scripts/workflows/TestImpact.py` and configure the job to execute them.
Keep TUnit and the matching Impact beta in sync. Validate representative edits and compare
with a full run when updating either package.

## Focused unit tests within the agent memory guard

The full `Respire.Tests` compilation can exceed the local agent's 2048 MB process-tree
limit before TUnit applies `--treenode-filter`. For local changes, use `RespireTestFilter`
to select source files **before compilation**, then select tests at execution time:

```powershell
& scripts/Invoke-AgentDotNet.ps1 -Verbose -SingleNode -DotNetArguments @(
    'build', 'tests/Respire.Tests/Respire.Tests.csproj', '-c', 'Release', '-f', 'net11.0',
    '-p:RespireTestFilter=TimeSeries*.cs')
if ($LASTEXITCODE -ne 0) { throw 'Focused build failed' }

& scripts/Invoke-AgentDotNet.ps1 -SingleNode -DotNetArguments @(
    'run', '--project', 'tests/Respire.Tests/Respire.Tests.csproj',
    '-c', 'Release', '-f', 'net11.0', '--no-build',
    '-p:RespireTestFilter=TimeSeries*.cs', '--',
    '--treenode-filter', '/*/*/TimeSeries*/*')
```

Use `net10.0` for the other supported framework. Patterns are relative to
`tests/Respire.Tests`; join multiple patterns with `|`, for example
`-p:RespireTestFilter=Networking/BlockingCancellationTests.cs|Networking/FakeRespServerTests.cs`.
Include all partial-class files and any other test classes the selected tests depend on.
A missing dependency produces a compiler error; add its source to the filter.
An entirely unmatched filter fails the build. Keep selections small; a broad selection
can still exceed the guard.

Focused builds retain the project's packages, references, analyzers, source generators,
resources, shared helpers, configuration, and original entry point. The tests implementing
the entry point's child-process probes are always compiled. Use `--treenode-filter` to
control which compiled tests execute.

Outputs and NuGet assets live under `bin/focused` and `obj/focused`, separate from the
full suite. Build again whenever the source selection changes, and pass the same source
filter to `run --no-build`. Different selections reuse the focused output directory;
do not build two selections concurrently in one checkout.
Omitting the property builds the complete suite. CI rejects source filtering and retains
full test coverage. Focused results are evidence for the selected tests, not a full-suite pass.

Keep the default guard limits and required diagnostics enabled. `-Verbose` reports the
peak sampled process-tree working set, including the compiler hosting source generators;
it does not measure an individual generator's managed heap. Run
`pwsh scripts/Test-FocusedTests.ps1` to check selection, retained infrastructure,
output isolation, and rejection of invalid/CI invocations.

## Mutation testing

[Mutato](https://mutato.dev) plants small bugs in `src/Respire` and reports the ones no
test in `tests/Respire.Tests` notices. `.mutato/config.json` holds the project pair, the
framework and the test classes Mutato cannot run. Install it once (it needs the .NET 10 SDK):

```bash
dotnet tool install -g dotnet-mutato
```

Scope every run. The whole library against the whole suite takes hours, and the
networking tests use loopback sockets and timed waits that make verdicts noisy. Pair a
narrow mutation scope with the unit tests for that code:

```bash
mutato --filter Respire.Protocol --test-class 'Respire.Tests.Protocol.*'
mutato --files '**/Internal/ByteGlob.cs' --test-class ByteGlobTests
mutato run --detach    # in the background: only the changes against origin/main
```

Reports land in `.mutato/reports/`, and detached runs in `.mutato/runs/`; both are
ignored by git. `mutato survivors` and `mutato mutant <handle>` read a detached run's
results.

Treat a survivor as a question, not an order. Most survivors in this codebase are
equivalent: a returned pool buffer, a stackalloc threshold, or a fast path that falls back
to a slower one with the same answer. Write a test when the mutant changes behaviour a
caller can see, such as accepting malformed RESP, mis-hashing a cluster key, or
mis-encoding text.

Keep unpaired surrogates out of test arguments. Mutato's coverage pass crashes on a test
whose display name contains one, so put such cases in a loop in the test body. The
classes listed in `exclude-test-classes` predate this rule.

## Validate the package

Every shipping project enables the SDK's
[NuGet package validation](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/package-validation/overview)
in `Directory.Build.props`. Validation runs during `dotnet pack`, including the Modular
Pipeline's pack step. A successful build alone does not run it. The Modular Pipeline skips draft
pull requests, so the Package Validation workflow (`.github/workflows/package-validation.yml`)
packs every project in `RespirePackageProjects` on every push to a draft and reports validation
errors before the PR is marked ready. To check locally, pack from the
repository root, for example:

```powershell
dotnet pack src/Respire/Respire.csproj -c Release
```

Pack all target frameworks together; overriding `TargetFrameworks` would hide discrepancies
between the net10.0 and net11.0 assets. Tests, samples, benchmarks, and the bundled analyzer
project are not independently packable.

Validation checks compatible assets within each package and compares each package with its
published baseline version on NuGet. Packing fails when a public API in the baseline is removed
or changed incompatibly without a [reviewed suppression](#intentional-breaks). The baseline is
`PackageValidationBaselineVersion` in the package-validation property group in
`Directory.Build.props`, and applies to every package in `RespirePackageProjects`. The SDK
downloads each project's baseline package during restore, using its package ID.

Keep the baseline fixed between releases. After each stable release, advance it so that APIs
added in minor and patch releases are protected too; an older baseline misses the removal of an
API added after it.

1. Check that every package in `RespirePackageProjects` has the new stable version on NuGet.
2. Set `PackageValidationBaselineVersion` to that version.
3. Restore and pack every shipping project with all target frameworks.
4. Remove suppressions that the new baseline makes obsolete, and review any new difference as
   described in [Intentional breaks](#intentional-breaks).

Do not advance the baseline to an unpublished version or change it merely to make a PR pass.
Do not use a pre-2.0 package as the stable contract.

A new package has no published baseline, so its restore fails while it inherits the shared
version. Clear the property in the new project's `.csproj` until its first stable release:

```xml
<PackageValidationBaselineVersion />
```

Remove that override when the shared baseline advances to a version that includes the package.

## ReadyToRun image size

An application that publishes with `PublishReadyToRun` compiles `Respire.dll` ahead of time, for
every command. The ReadyToRun size workflow fails a pull request that makes the result larger than
the limit in `scripts/Verify-ReadyToRunSize.ps1`. To measure it locally:

```powershell
pwsh scripts/Verify-ReadyToRunSize.ps1
```

A sudden jump usually means that a struct wrapping a command goes back through the generic send
methods. The compiler then produces the whole send path again for every combination of command and
wrapper. Hide the wrapped command type before sending it again. Raise the limit only for growth that
is understood, such as many new commands, and give the measured size in the pull request.

## Intentional breaks

For stable APIs, preserve compatibility in minor and patch releases. Schedule an intentional
break for a major release and describe the affected callers and migration in the PR and feature
guide. Updating `PublicAPI.Shipped.txt` or `PublicAPI.Unshipped.txt` does not approve a binary
break or suppress package validation.

When a reviewed break produces an ApiCompat error, generate candidate suppressions for only
the affected project:

```powershell
dotnet pack src/Respire/Respire.csproj -c Release -p:ApiCompatGenerateSuppressionFile=true
```

Review `src/Respire/CompatibilitySuppressions.xml` before committing it. The SDK reads this
file automatically. Keep only entries for the approved change, retaining the diagnostic ID,
exact target, left and right assets, and `IsBaselineSuppression` value. Add an XML comment
explaining the reason and linking the issue. A baseline exception must use
`IsBaselineSuppression=true`; it must not exempt differences between assets in the new package.
Then pack again **without** the generation flag to prove the reviewed exceptions are sufficient.

Do not disable validation, add broad `CPxxxx`/`PKVxxx` entries to `NoWarn`, or check in automatic
suppression generation. Restore an accidentally dropped framework instead of suppressing its
diagnostic. When a supported framework is intentionally retired in a major release, document
the migration and review that framework exception separately. After each stable release, advance
the baseline and remove obsolete suppressions; unused suppressions fail validation by
default. See the SDK's
[suppression format](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/diagnostic-ids#how-to-suppress).

## Experimental APIs

The [RSP0001–RSP0006 surfaces](website/docs/experimental-apis.md) remain outside the stable compatibility
promise, including in minor and patch releases. Keep their `ExperimentalAttribute` markers
and public API declarations accurate. The compiler opt-ins in `NoWarn` do not constitute
ApiCompat suppressions.

If package validation reports a change to an experimental API, use the same per-project,
per-target suppression review above. Verify that the old API was experimental in the baseline
assembly (directly, through its containing type, or at assembly level), and record its RSP ID
and the reason in the XML comment and PR. Adding an experimental marker to a previously stable
API does not authorize breaking that API. Do not suppress the whole core assembly to exempt
its few experimental members, or suppress framework discrepancies. When an API becomes stable,
remove its experimental marker and reassess its suppressions at the next baseline update.

## Documentation website

Use Node.js 24 and the npm version in `website/package.json`'s `packageManager` field.
From the repository root, install the committed dependency tree and build the site:

```shell
npm ci --prefix website
npm run build --prefix website
```

The build runs the website tests, generates the static pages and local-search index,
and repairs the generated LLM documentation links. To check development serving:

```shell
npm start --prefix website -- --no-open
```

Open the printed URL and check a documentation page. Also serve the production build
with `npm run serve --prefix website` to check local search; its index is generated
during the production build.

### Transitive dependency warnings

The dependency tree checked on October 21, 2026 still emits one deprecation
warning during installation. It has no published replacement within the current
parent's supported dependency range:

| Warning | Dependency path | Upstream change needed |
| --- | --- | --- |
| `whatwg-encoding@3.1.1` | `@easyops-cn/docusaurus-search-local@0.55.3` → `cheerio@1.2.0` → `encoding-sniffer@0.2.1` | A Cheerio release containing [cheerio#5157](https://github.com/cheeriojs/cheerio/pull/5157), which updates `encoding-sniffer` to 1.0.2 and uses `@exodus/bytes`. See [cheerio#4977](https://github.com/cheeriojs/cheerio/issues/4977). |

`encoding-sniffer@1` is outside Cheerio 1.2.0's `^0.2.1` range, and
`webpack-dev-server@6` is outside Docusaurus 3.10.2's `^5.2.2` range. Do not force
these major upgrades through overrides just to silence warnings. Track the parent
releases and review their compatibility first.

For [#2096](https://github.com/thomhurst/Respire/issues/2096), `package.json` pins
`uuid@14.0.3` only beneath `sockjs@0.3.24` to remove
[GHSA-w5hq-g745-h8pq](https://github.com/advisories/GHSA-w5hq-g745-h8pq).
SockJS's published `lib/transport.js` imports `require('uuid').v4` and calls
`uuidv4()` without arguments to create connection IDs. It never calls the affected
v3/v5/v6 functions or supplies output buffers, so this path does not reach the
advisory's vulnerable operations. The site's Docusaurus configuration also keeps
webpack-dev-server's default `ws` transport rather than selecting SockJS. UUID 14
is an ES module; the supported Node 24 runtime lets SockJS load its named exports
through `require()`, preserving the argument-free v4 behavior. The scoped
override is covered by output-buffer regression tests and a real SockJS WebSocket
connection/message test in `scripts/sockjs-uuid.test.mjs`.

Remove this override when a compatible SockJS release includes
[sockjs-node#315](https://github.com/sockjs/sockjs-node/pull/315), which removes
`uuid`, or Docusaurus supports a development server without SockJS. The remaining
braces recursion advisory is tracked separately in
[#1998](https://github.com/thomhurst/Respire/issues/1998).

When a compatible update is available, update the affected dependency and commit
`website/package-lock.json`. Check the resolved paths:

```shell
npm explain whatwg-encoding --prefix website
npm explain uuid --prefix website
npm ls @easyops-cn/docusaurus-search-local cheerio encoding-sniffer @docusaurus/core webpack-dev-server sockjs --prefix website
```

Run each `npm explain` command separately: an absent package produces a
`No dependencies found matching` error and exit status 1. This is expected after
that package is removed. A combined command can succeed for the remaining package
without reporting the missing one. Repeat a
clean `npm ci`, the production build and search check, and the development-server
check before removing these notes. Keep install warnings visible while the upstream
release work remains outstanding.
