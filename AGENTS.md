# Repository Guidelines

## Release notes

Do not create or maintain a release notes or changelog file (for example `docs/RELEASE_NOTES.md` or `CHANGELOG.md`). GitHub generates release notes from merged PRs, and a shared file causes merge conflicts between PRs. When a rebase or merge hits a conflict on `docs/RELEASE_NOTES.md`, resolve it by deleting the file (`git rm docs/RELEASE_NOTES.md`). Never restore it. Describe user-facing changes in the PR title and description instead.

## Design docs

Do not recreate `docs/API_DESIGN.md` or add another spec, status list, or roadmap file that feature PRs must update. Such shared files caused merge conflicts between most PRs. Document user-facing features in the feature's guide in `website/docs`. When a rebase or merge hits a conflict on `docs/API_DESIGN.md` or `website/docs/roadmap.md`, resolve it by deleting the file (`git rm <file>`). Never restore either.

## Documentation site

`website/docs` and `README.md` are for people using Respire. Write what a feature does, when to use it, how to use it, and its real limitations, stated plainly. Keep these out of the site: roadmaps, status lists, audit or acceptance narratives, benchmark provenance, dated status lines, links to issues, PRs or workflow runs, and contributor or CI process. Engineering evidence belongs in `docs/` (for example `docs/TRANSPORT_WRITE_EVIDENCE.md`), and contributor process belongs in `CONTRIBUTING.md`. New guides need a `website/sidebars.js` entry.

## Source escape sequences

Several PR builds failed with `CS1010: Newline in constant` because a tool expanded `\r\n` inside a C# string literal into real line breaks before the file was written. Write source with file-editing tools, or with a quoted heredoc (`<<'EOF'`). Do not use `echo -e`, `printf` format strings, interpolated PowerShell strings, or non-raw string literals in a generating script for this. Build the changed projects before you push.

## C# style

For C# changes, follow the [shared EditorConfig profile](https://github.com/thomhurst/editorconfig/blob/0cef31e579d76c43b19a02024e672c1d0173629c/.editorconfig) and [C# style guide](https://github.com/thomhurst/editorconfig/blob/0cef31e579d76c43b19a02024e672c1d0173629c/csharp.md). Use the repository's local settings if these references are unavailable, and report the unavailable references.

Use braces for all control-flow bodies, including single statements. Separate logical groups with one blank line and keep related statements together. Preserve the supported language version and local EditorConfig overrides.

Use [Curb](https://github.com/nullean/curb) for formatting. Run `curb format <changed-path>` and `curb check <changed-path>` on changed C# files. Install the CLI with `dotnet tool install --global curb-cli --version 0.16.0` if needed; the repository was formatted with that version. Keep Roslyn build analysis enabled for style rules that require compilation. Limit formatting to the code you change.

## Allocation tests

Zero-allocation assertions must use `AllocationMeasurement.WithoutConcurrentGc` with an unkeyed `[NotInParallel]` test, warmed no-inline measurement methods, and a positive control. A bare `GC.GetAllocatedBytesForCurrentThread()` delta is flaky on CI. See `docs/ALLOCATION_MEASUREMENT.md`.

## Benchmark workflows

Benchmark workflows (`.github/workflows/benchmark-*.yml`) run on net11.0 only, to save runner minutes. Do not add a net10.0 matrix leg or a `10.0.x` SDK install to a benchmark workflow, and do not write net10.0-only benchmark gates. net10.0 correctness coverage belongs in `ci.yml`, `test-full-net10.yml` and `stress-tests.yml`.

Keep benchmark builds cheap:

- A benchmark workflow that installs .NET sets `RunAnalyzers: 'false'` in its top-level `env`; `scripts/workflows/BenchmarkWorkflowPolicy.py` enforces this. Analyzers do not change the measured assemblies, and the environment variable also reaches BenchmarkDotNet's build of its generated project.
- `Directory.Build.targets` keeps that generated-project build on the normal `bin/obj` outputs. Build the benchmark project once per source (or let the first `dotnet run` build it), and do not pass build properties to only some phases: a property that differs from the first build makes every phase recompile the product.
- Measure `Medium` with `--launchCount 1` unless the workflow fails on confidence intervals (an improvement or acceptance gate) or reads per-launch data (`LaunchIndex`, per-process counters). One launch keeps the 15 measured iterations at half the cost; a gate on intervals keeps two. `benchmark-compare.yml` keeps two launches when a caller sets `improvement-methods` or `interval-gate`.

## Running benchmarks

Pull request benchmark workflows start only when someone adds their label. They have no path triggers, so ordinary PR pushes do not run them. Run a benchmark only when you change a hot path and want to check its performance. To start one, add the workflow's label to the pull request, for example `gh pr edit <number> --add-label run-transport-benchmarks`. The run measures the pull request as it is when you add the label. To measure a later push, remove the label and add it again. Do not add a benchmark label again after a push that changes no measured source, such as a rebase that does not change measured code, or a test, documentation or CI fix. The earlier result still stands: say so in the PR description. A confirmed regression that is neither fixed nor accepted still needs a fix or acceptance, even though a new head no longer shows the failed run. Choose the benchmark that covers the code you changed, and report the result in the PR description. Start with the performance gate (`run-performance-benchmarks`): it picks the benchmark classes whose source paths the pull request changed, from `benchmarks/performance-gate.json`, runs each class as its own `benchmark-compare.yml` job, and reports one `Performance gate` result. Its plan job's summary lists the selected classes and the files that selected each. An edit to `benchmarks/performance-gate.json` selects only the classes whose entries it adds or changes; other shared files still select every class. A changed core source file that no class claims (for example `src/Respire/RespireClient.cs`) selects only the catalog's `fallback-classes`, a few hot-path classes; the nightly gate still measures every class for such a change after merge. A class that an earlier gate run on the same pull request flagged with a suspected or confirmed regression stays selected on later heads, whatever files they change, until a run measures it without a suspected case. The plan summary names the run that flagged it, so push the fix and apply the label again. Claim a file in a class's `paths` only when that class measures the file's code: a claimed file no longer selects the `fallback-classes`. The gate runs at most three class jobs at once so concurrent pull requests and CI share the runner pool. The gate fails on a confirmed regression. Each class measures baseline A, then the candidate, and measures baseline B only when the candidate does not already pass against A: a suspicion needs a candidate worse than both baselines, so B cannot change any other result. A case is suspected when its candidate confidence interval sits above both baseline intervals and its mean is slower than the slower baseline by more than the class's `regression-threshold` percent (default 5; a class's `regression-threshold-methods` limits that threshold to the listed methods, such as nanosecond cases that move with JIT code placement, and its other cases keep 5; in a `Medium` class, which measures two launches, the candidate's fastest launch must also be slower than the slower baseline's fastest launch by more than the threshold, so one slow benchmark process cannot raise a suspicion on its own), or when its allocation per operation exceeds the larger baseline by more than the difference between the two baselines plus the class's `allocation-tolerance` bytes (default 23, one byte less than the smallest .NET object, so one new object per operation over equal baselines is still flagged while a few bytes of amortized background allocation are not; a class tolerance must exceed 23; a class's `allocation-tolerance-parameters`, such as `Scenario=CoalescedSingle`, limits that tolerance to the cases with one of those benchmark parameters, and its `allocation-tolerance-methods` to the listed methods, and its other cases keep 23). BenchmarkDotNet's report keeps one launch's allocation, so when the comparison logs have a `// GC:` sample for every launch, the gate uses them instead: the baselines and spread come from all baseline launches, and every candidate launch must exceed the limit, so one process that picks up background allocation cannot raise a suspicion on its own. Each class with a suspected case is measured once more in a `Repeat` job with the JIT's loop alignment turned off and unused padding methods compiled before any benchmark code (`DOTNET_JitAlignLoops=0 RESPIRE_BENCHMARK_CODE_PADDING=2`, see `benchmarks/Respire.Benchmarks/CodeLayoutPadding.cs`), which moves the measured code to different addresses in both sources, and the gate fails only on a case the repeat flags again. A slowdown that comes only from where one build's code lands therefore rarely confirms. When a pull request causes a confirmed regression on purpose, a maintainer accepts it: the PR body names the accepted cases and the reason under an `## Accepted performance regression` heading, and a user with write access applies the `accept-performance-regression` label after the failed `Performance gate` run. `scripts/Assert-PrGreen.ps1` then lets that failed verdict pass; a later gate failure, for example on a new head, needs the label applied again. Reapplying the gate label on the same head does not clear a confirmed regression: `Assert-PrGreen.ps1` counts the verdict of every label-triggered run on a head, so a later passing run leaves the earlier failure in place, even after a catalog change such as a new tolerance. Only acceptance or a new head clears it. Agents never apply that label: write the heading and add `needs-human` naming the decision. The `Find suspected regressions` and `Performance gate` job summaries list suspected, confirmed and cleared cases. Do not add `paths`, `push`, `opened` or `synchronize` triggers to a benchmark workflow. A new benchmark that compares one fixture against the merge base is a class in `benchmarks/performance-gate.json`, not a new workflow: give it the fixture, its `benchmark-compare.yml` inputs, and the source paths that should select it. A benchmark fixture that the gate does not run goes in the catalog's `unmeasured` list instead; `PerformanceGateTests` fails until every fixture is a class or listed there. Other files in the benchmark project are shared helpers and select the `fallback-classes` on a pull request and every class nightly. Add a separate workflow only for a check the gate cannot run. That workflow gets its own `run-<name>-benchmarks` label and a `pull_request: types: [labeled]` trigger. Create the label with `gh label create` if it does not exist.

Benchmark concurrency groups must include `github.event.label.name` alongside their existing workflow, PR and optional head/matrix scope. Every label event starts each label-triggered workflow before its jobs evaluate their conditions; an unrelated label must not cancel an active comparison whose jobs were selected. Reapplying the same label still supersedes an older run within the same group. For workflows that also support manual dispatch, the empty label segment retains their existing branch/matrix cancellation scope.

| Workflow | Label |
| --- | --- |
| `benchmark-client-cache.yml` | `run-client-cache-benchmarks` |
| `benchmark-cluster-routing.yml` | `run-cluster-ready-benchmarks` |
| `benchmark-cluster-replica.yml` | `run-cluster-replica-benchmarks` |
| `benchmark-connection-contention.yml` | `run-connection-contention-improvement-benchmarks` |
| `benchmark-inflight.yml` | `run-inflight-benchmarks` |
| `benchmark-local-initialization.yml` | `run-local-initialization-benchmarks` |
| `benchmark-mapper.yml` | `run-mapper-benchmarks` |
| `benchmark-performance-gate.yml` | `run-performance-benchmarks` |
| `benchmark-pinned-receive.yml` | `run-pinned-receive-benchmarks` |
| `benchmark-sentinel-routing.yml` | `run-ready-strategy-benchmarks` |
| `benchmark-standalone-replica.yml` | `run-standalone-replica-benchmarks` |
| `benchmark-thread-pool.yml` | `run-thread-pool-benchmarks` |
| `benchmark-transport.yml` | `run-transport-benchmarks` |
| `benchmark-unix-sockets.yml` | `run-unix-sockets-benchmarks` |
| `benchmark-valkey-glide.yml` | `run-valkey-glide-benchmarks` |
| `benchmark-value-codecs.yml` | `benchmark-value-codecs` |

`run-connection-contention-improvement-benchmarks` requires the candidate's timing confidence interval to sit below both control intervals for each of the two GET workloads, and summarises process CPU per GET. The performance gate covers ordinary regression checks for that fixture.

`run-pinned-receive-benchmarks` runs no benchmark: it runs the receive-path lifetime tests on Windows and Linux. The performance gate measures `PinnedReceiveBenchmarks` on both runners.

A comparison against a pinned historical `control-sha` measures that commit on net11.0, so the control must target net11.0. Commits from before the net11.0 retarget cannot be controls; `benchmark-compare.yml` fails early when a control does not target the benchmark framework.

`benchmark-comparison.yml` and `benchmark-redis-throughput.yml` are not pull request comparisons. `benchmark-valkey-glide.yml` is not a base-versus-head comparison either: its label measures the pull request head against Valkey GLIDE, and it also supports `gh workflow run`. `benchmark-compare.yml` is a reusable workflow that the label-triggered workflows call; do not run it directly. Start them with `gh workflow run <file>`. `benchmark-comparison.yml` and `benchmark-redis-throughput.yml` also run weekly on a schedule; the weekly comparison run refreshes the published performance docs.

`benchmark-nightly-performance.yml` runs the performance gate's classes every night on `main`. It compares the `main` head with the head of the last successful nightly run, selects classes from the files changed between them, and skips when `main` has not moved. Like the pull request gate, it measures classes with a suspected regression once more. For each class with a regression that the repeat confirms, it opens a `Nightly benchmark regression: <class>` issue, or comments on the open one, and the run passes, so the next night starts from the measured head. Fix the regression, or have a maintainer accept it, and then close the issue: later nights compare against the slower code and do not report it again. A measurement or infrastructure failure fails the run and leaves the control where it was, so the next night measures that range again. When the last measured head is no longer on `main`, the run warns and measures from the merge base. To measure from a chosen commit, for example to check a fix against the code before the regression, run `gh workflow run benchmark-nightly-performance.yml -f control-sha=<full main SHA>`.

## Agent output locations

Do not write logs, reports, PR body drafts, clones or tool downloads loose in the repository's parent directory or in the main checkout. Each kind of output has one home, listed in `.claude/skills/issue-pr-loop/references/repository.md` § Output locations; evidence goes in `<repo-parent>/Respire-evidence/<lock-name>/`.

## Never wait on results

Do not wait for CI, reviews, benchmark runs, reviewer replies, or any other asynchronous result. Do not sleep, poll, run `gh pr checks --watch` or `gh run watch`, or schedule a monitor to wait for one. Instead, push or record what you have, release the item, and pick up another issue or PR. The result is usually ready when you come back to the item on a later pass. When you start a benchmark by label, move on at once and report the result in the PR description on that later pass.

## Pull request reviews

- Before branching, check open issues and PRs related to your issue. Work related issues together in one PR when they share a root cause, or when they change the same area or related functionality closely enough to share context, edits, and validation: one read of the code, one test run, and one review, instead of parallel PRs that conflict in the same files. Also bundle small, well-understood fixes while the combined diff stays easy to review. Keep larger or uncertain work separate. Put a separate `Closes #<n>` line in the PR body for every fully delivered issue. Details: [issue-pr-loop § Issue groups and small-fix bundles](.claude/skills/issue-pr-loop/SKILL.md#issue-groups-and-small-fix-bundles).
- Changes that only edit documentation (including agent instructions and skills), code comments, or both can be pushed straight to `main` without a PR or review cycle, including when that bypasses the PR and status-check rules on `main`. Read the full diff first: every changed line must be documentation text or a comment. Comments that tools act on (such as `// @ts-ignore` or `// ReSharper disable`), docs-site code, configuration and dependencies, and workflow files are not included. Run the checks that cover the changed files first (for example the docs build, or a compile for XML doc comments), rebase on the latest `origin/main`, and never force-push. A change that also touches anything else goes through a PR.
- Open every agent-created pull request as a draft (`gh pr create --draft`), whether or not the issue-pr-loop is running, and follow `.claude/skills/issue-pr-loop/references/draft-review.md`. Build and test CI does not run on drafts. Mark the PR ready only when Claude Code Review and Codex have both approved the current head and every finding is dispositioned, then immediately arm native auto-merge with `scripts/Enable-AutoMerge.ps1`. CI then runs once on that head, and GitHub merges it when the required `CI Passed` check passes. Never arm a draft, and never call `gh pr merge --auto` directly.
- Every review cycle, check both review threads (`pulls/<N>/reviews`, `pulls/<N>/comments`, GraphQL `reviewThreads`) and PR conversation comments (`issues/<N>/comments`). Reviewers differ: Claude often posts its review as a conversation comment, while other agents use review threads. A finding on either surface needs a disposition before merge.
- Resolve each PR review thread, whether a human or a bot opened it, as soon as you have dispositioned it: the fix is pushed to the PR head and your reply names the commit, or your reply pushes back on the finding with evidence. Leave a thread open only while it has no disposition. If the reviewer replies after your disposition, unresolve the thread and handle the reply.

## Autonomous self-improvement

Treat every problem you notice as work to act on, whether you find it while testing, developing, reading code, reviewing, or doing anything else. Examples include bugs, flaky or failing tests, incorrect docs, misleading comments, broken tooling, and gaps in these instructions.

- If the fix is trivial and low-risk, fix it as part of the current work and mention it in the PR description.
- If the fix is out of scope for the current work, raise a GitHub issue at the point you discover it so it can be fixed later. Include what you saw, where you saw it (file and line, command, or CI run), how to reproduce it, and the expected behavior. Search existing issues first, and add to a matching issue instead of opening a duplicate. Write it as [Writing issues](#writing-issues) describes.
- Do not ignore a problem because it existed before your change or is unrelated to it.

### Writing issues

Every issue must be understood by a reader who has never seen Respire, from its title and first paragraph alone. This matters most in another project's repository: its maintainers do not know our code, terms or constraints, and an issue they cannot follow gets ignored or closed.

- **Title:** the observed problem or the requested capability in that project's own API terms, for example "`BasicPublishAsync` rejects `ReadOnlyMemory<byte>` header values". No Respire names or shorthand.
- **Summary first:** open with two or three plain sentences: what happens, what you expected, and why a user of that project would care. Details come after.
- **Their vocabulary, not ours:** do not use Respire's internal type, component or decision names, or our own targets and budgets; say what the code does instead. Use the project's issue template when it has one.
- **Short sections:** Summary, Reproduction, Expected and actual, Environment (exact versions); for a feature, Proposal instead of Expected and actual. The reproduction is minimal and self-contained, never needs Respire, and source links are pinned to the tag you checked.
- **One ask, stated once:** one problem per issue. End with a direct question or request, not a menu of options.
- **Cut what the maintainer does not need to act:** investigation narrative, hedging, our workarounds, local paths, worktree names, internal CI details. Mention Respire once, at the end, with a link to the tracking issue.
- **Check before filing:** search the project's open and closed issues, and its `main` branch and unreleased release notes, not only the version we use.
- **Reread as the maintainer:** could they tell within 30 seconds what is wrong and what you are asking? If a maintainer says an issue is unclear, rewrite the body in place, then reply with a short plain summary.

When a parked intermittent failure recurs, link the failing run on its issue and remove `on-hold` so the [issue/PR loop](.claude/skills/issue-pr-loop/SKILL.md) can pick it up again.
