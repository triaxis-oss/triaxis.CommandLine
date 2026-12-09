# CLAUDE.md

## Project

Opinionated extensions on top of System.CommandLine for building CLI tools with
attribute-based command discovery and dependency injection.

## Structure

```
src/triaxis.CommandLine/               Base package (System.CommandLine + M.E.DI + M.E.Configuration)
src/triaxis.CommandLine.ObjectOutput/  Output formatters (Table, JSON, YAML, Raw)
src/triaxis.CommandLine.Serilog/       Serilog logging + verbosity options
src/triaxis.CommandLine.Tool/          Opinionated all-in-one (UseDefaults)
docs/                                  The reference; docs/README.md is the index
examples/                              Hello, ObjectOutput, BindingShowcase, WebHost, hello.cs
```

## Docs

`README.md` is the shop window — the pitch, the install, one example, and the table of
links. Everything longer than a paragraph belongs in `docs/`, with
`docs/getting-started.md` as the guided tour and the rest as deep dives; a change that
grows the README instead of the page it belongs to is going the wrong way.

Every package packs the root README, but as a **rewritten copy**: nuget.org resolves a
relative link against the package page, so `Directory.Build.targets` absolutizes every
relative link against `$(RepositoryUrl)/blob/$(ReadmeLinkRef)/` before packing
(`ReadmeLinkRef` defaults to `main`; the release workflow passes the tag, so a published
package's links keep pointing at the sources it was built from). Relative links in the
README must therefore stay repo-relative and extension-complete — `docs/hosting.md`, not
`./docs/hosting` — or they rewrite into 404s.

## Build & Test

```
dotnet build src/triaxis.CommandLine.sln
dotnet test src/triaxis.CommandLine.sln
dotnet build examples/Examples.sln
```

Examples target net8.0; the libraries target netstandard2.0 and netstandard2.1.

## Code Style

- **Braces**: Always use braces for `if`, `foreach`, `try`, etc. — even single-line bodies.
- **LangVersion**: 14. Use collection expressions (`[]`), file-scoped namespaces, primary
  constructors, `is not null` over `!= null`, etc.
- **Nullable**: Enabled everywhere. No `#nullable disable`.
- **Extension methods**: Take the concrete `ToolBuilder` to enable fluent chaining.
  Return `ToolBuilder` for the same reason.
- **Naming**: Follow .NET Framework Design Guidelines. No `Is` prefix on boolean
  properties (use `Required`, `Implicit`, `Hidden` — not `IsRequired`, etc.).

## Architecture

### ToolBuilder

`ToolBuilder` owns builder state: `IServiceCollection`, middleware list,
`IConfigurationManager`, and the `RootCommand` tree. `Run`/`RunAsync` builds the
`ServiceProvider`, then delegates to `ParseResult.Invoke`/`InvokeAsync` — System.CommandLine
handles dispatch, Ctrl+C, and default exception handling.

### Source-generated umbrella class per command

Each `[Command]` class gets one `internal static class {SafeName}` umbrella in
`triaxis.CommandLine.Generated`. The umbrella holds the binder helpers and one
nested action class per entry point — `Action` for the primary, plus one named
after each `[ActionOption]` method (so the tree wiring reads as
`new Greet.Action(...)` and an action option as `new Greet.MigrateAsync()`).
`{SafeName}` folds every character that is not a letter or digit to `_` — a command name
only has to survive the tokenizer, so it can hold `.`, `+`, or whitespace, and anything
the identifier grammar rejects used to emit uncompilable C# (`class Group sub`) instead of
a diagnostic. Names that can never be *typed* — empty, or containing whitespace, the usual
sign that `[Command("group sub")]` was meant as a path — are rejected as `TXCL008`.
The per-command lifecycle is split across three methods on the umbrella so the
nested action class can stage them as needed:

- `CreateInstance(ParseResult [, IServiceProvider])` — `new T(ctor-DI?)` with an
  object initializer that writes the parsed values for required `[Argument]` /
  `[Option]` members and required `[Options]` segments, plus `default!` placeholders
  for required `[Inject]` members (`InjectServices` overwrites them). The provider
  parameter is only present when ctor DI is in play.
- `BindOptions(T, ParseResult)` — resolves nested `[Options]` containers and binds
  the non-required `[Argument]`/`[Option]` members from `parseResult`.
- `InjectServices(T, IServiceProvider)` — assigns every `[Inject]` member (required
  and non-required), so all DI wiring lives in one place.

For `Execute`/`ExecuteAsync` the action runs the three in order, then delegates to
`ICommandExecutor`. For an instance `Configure` method, the action constructs and
binds the command at `ICommandConfigurator.Configure` time so the user's hook can
observe parsed values, stashes the instance, and reuses it at `InvokeAsync` (only
`InjectServices` runs in the second phase).

### CommandTreeNode

Lightweight model returned by the source-generated `CreateCommandTree` factory.
Describes the command tree structure (name, description, aliases, action, arguments,
options, subcommands) without using System.CommandLine types. `ApplyTo(Command)` walks
the model and creates fresh `Command`/`Argument<T>`/`Option<T>` instances directly on
the target tree, avoiding parent-tracking issues with System.CommandLine's
`ChildSymbolList`.

### SubcommandArgumentGuard

S.CL's tokenizer descends into a subcommand as soon as a token matches its name, with no
regard for the parent's unfilled argument arity — `tool a b sub c d` binds `a b` to `tool`
and leaves `c d` for `sub`, silently splitting one command line across two commands.
Everything before that switch is read against the parent, so its non-recursive options bind
there too — `tool --parent x sub` sets an option `sub` never declared, while `tool sub
--parent x` is correctly rejected (the option is not in `sub`'s `ValidTokens()`). A token it
matches as neither command nor option falls through to the next unfilled positional argument
whatever it looks like, so a mistyped `--dyr-run` becomes a value. Its
help renderer agrees, walking `c.Parents` in both `GetUsage` and `GetCommandArgumentRows`,
so the parent's arguments show up in the subcommand's usage line and arguments section
(options it already scopes correctly, so help needed no option-side fix).
None of it offers a hook (`ValidTokens()`, `ParseOperation`, and `HelpBuilder` are internal;
`HelpAction` is sealed), so `ToolBuilder.Parse` corrects it from the outside:

- **Parsing** — every command gets a validator (any of them can be the innermost one, and
  only the innermost command's `Validators` run —
  `CommandResult.Validate(isInnermostCommand)` — hence also the walk up
  `SymbolResult.Parent` for the ancestors). It reports two things as unrecognized:
  - an ancestor's positional arguments and *scoped* options. Scoped means neither
    `Recursive` (declared for the subtree on purpose) nor carrying an `Action` (`--help`,
    `--version`, `[ActionOption]` — they replace the invocation instead of binding a value).
    Options are matched on `OptionResult.Implicit`/`IdentifierToken`, **not** `Tokens` — an
    `OptionResult`'s tokens are its *values*, so a zero-arity flag has none and a token
    count check misses it.
  - the command's own tokens that look like options. `CommandResult.Tokens` is exactly the
    tokens bound to that command's positional arguments (an option's values hang off the
    `OptionResult`), in command-line order. `--` is handled by counting the args after it in
    `ToolBuilder`'s raw `_args` and skipping that many from the end — post-`--` tokens are
    always the trailing positional tokens of the innermost command, and the token itself
    carries no usable marker (`Token.Position` and `Token.Symbol` are internal). A lone `-`
    and negative numbers are not options.
- **Help** — every `HelpOption.Action` in the tree is wrapped in a `ScopedHelpAction` that
  sets `Hidden` on the ancestors' arguments around the inner action's render (both help
  sections already filter on `Hidden`). This also covers the help printed after a parse
  error — `ParseErrorAction.WriteHelp` resolves the same `HelpOption.Action`. The wrap has
  to reach unshadowed ancestors too, the root above all, since that is where the recursive
  `HelpOption` lives.

Installed at parse time, not in `ApplyTo`, so manually built commands (`GetCommand`, direct
`RootCommand` edits) are covered and construction order is irrelevant.

### ICommandExecutor / DefaultCommandExecutor

Registered in DI. Runs the middleware chain around command execution, then calls
`EnsureCompleteAsync` on the result. Catches `CommandErrorException` and logs it, or
writes it to stderr when the default `LoggerFactory` has no provider.
Replaceable via `ConfigureServices`.

### Middleware

`AddMiddleware(async (context, next) => { ... })` wraps command execution.
First registered = outermost. ObjectOutput adds a middleware that formats the result
after `next()`.

### Cancellation

System.CommandLine's `ProcessTerminationTimeout` handles Ctrl+C/SIGTERM and passes
a `CancellationToken` to the action. Commands accepting `CancellationToken` get
cooperative cancellation. Commands that don't trigger `Environment.FailFast`
(the registration is disposed after the command returns so it doesn't affect middleware).

### Generated object descriptors

`ObjectDescriptorGenerator` (second `IIncrementalGenerator` in the SourceGenerator
project, source-linked into `triaxis.CommandLine.Tests`) emits an `IObjectDescriptor`
per command output type, walked transitively through nested members and collection
element types. Ordering/visibility/format resolve at generation time, so the emitted
field array is already final and accessors are direct property reads — no
`TypeDescriptor`, no `MakeGenericType`, no `triaxis.Reflection`.

A `[ModuleInitializer]` registers the lookup with `ObjectDescriptorRegistry` (in the
**base** package, next to the interfaces, so generated code needs only
`triaxis.CommandLine`). `DefaultObjectDescriptorProvider<T>` and
`RuntimeObjectDescriptor.For` both consult it first.

`ObjectFieldVisibility` has four levels. `Standard`/`Extended`/`Internal` are *filters* the
table formatter applies (`Wide` filters at `<= Extended`, so `Internal` never reaches any
table) — the field stays in `Fields`, which is why `Internal` still appears in JSON/YAML.
`Hidden` is different: the field is dropped when the descriptor is built, in both
`SimpleObjectDescriptor` and the generator, so nothing descriptor-driven can emit it and
`Filter`'s "everything was filtered, show it all" fallback cannot resurrect it. `Raw` is
`ToString()` and consults no descriptor, so a record still leaks a `Hidden` member there.

Tuples are flattened at generation time — each element's members are lifted onto the
tuple so ordering anchors reach across elements, and an element with no members becomes
one field named after it (so `(string City, int Count)` gives City/Count, where the
reflective descriptor gives a single `Length`). Interfaces, abstract types, `object` and
`DataTable` are still left to run time.

Cycle guard: register the descriptor in `collected` **before** recursing into member
types, and keep the type in `visiting` until the recursion returns — releasing either
early sends a self-referencing graph into infinite recursion.

### netstandard2.0 / .NET Framework traps

Run `dotnet test src/triaxis.CommandLine.sln -f net48` before pushing — it needs `mono`
on Linux and catches things the other legs cannot:

- `ITuple` is netstandard2.1+, so the tuple descriptor used to be `#if`'d out of the
  ns2.0 asset and every tuple silently rendered as `{}` on .NET Framework.
  `TupleTypes.IsTuple` matches the type name instead, so tuples work on every target.
- `GetGetter()` (triaxis.Reflection.PropertyAccess 1.3.0, ns2.0 asset) **recurses into
  itself** when handed a `FieldInfo` and overflows the stack. Tuple elements are fields,
  so that path uses `MemberValueGetter` instead.
- Generated code needs `[ModuleInitializer]`, which .NET Framework lacks — consumers
  supply it via PolySharp, as this repo's own `.Tests` projects do. Do **not** emit a
  polyfill from the generator: it collides with PolySharp's copy (CS0101).
- `GeneratorTestCompilation` must reference everything the *generated* code binds, not
  just the test source. Only `GeneratedSourceCompilesCleanly` notices when it doesn't.
  Its polyfill probe requires a **public** definition — several netstandard libraries
  (System.CommandLine included) embed `internal` copies of `IsExternalInit` that a
  metadata lookup returns but test source cannot use.

### NativeAOT

`PublishAot` works. The blockers were all *generic instantiation over value types*, which
AOT cannot synthesise: an open-generic DI registration resolved via `MakeGenericType`
failed for every struct output type — and therefore every tuple. The generator now emits
closed `IObjectOutputHandler<T>` **and** `IObjectDescriptorProvider<T>` registrations
(closing only the handler leaves its constructor dependency open, which fails the same
way). Handler emission is gated on the ObjectOutput package being referenced; descriptors
are not, since they need only the base package.

`AddCommandsFromAssembly()` uses `Assembly.GetEntryAssembly()` — `GetCallingAssembly()`
throws `PlatformNotSupportedException` under AOT, which broke the documented one-liner on
its first call.

Measured: 3.38 MiB for a command-only tool with zero warnings, 4.31 MiB with object output
and 2 residual IL2075 (`GetInterfaces()` element-type lookup, works at run time).
`DataTable` stays unavailable — its shape is only known at run time.

**Everything reflective must sit behind `ObjectOutputFeatures.ReflectionFallbackEnabled`.**
Leaving one branch reachable (the tuple path originally was) keeps the whole reflective
graph alive and the trimmer drops none of it. That covers the open-generic DI registrations
and the `DataTable` handler in `UseObjectOutput` too — rooting those kept
`DataTableDescriptor`'s `MakeGenericType` alive and IL3050 non-zero even when every output
type was generated. `EnableObjectOutputReflectionFallback=false`
→ `.targets` → `RuntimeHostConfigurationOption` → `ILLink.Substitutions.xml` stubs the
property to `false` → dead branch → measured 7 trim warnings to 0, with
`System.ComponentModel.TypeConverter.dll` dropped entirely.
`triaxis.Reflection.PropertyAccess.dll` still ships, trimmed to ~5 KB: `IObjectField.Accessor`
is typed as its `IPropertyGetter`, so generated descriptors keep the interface alive. Dropping
it too would mean moving that abstraction into the base package. (Measure with a probe that
actually *reads* through `Accessor` — one that only looks at field names trims the assembly
away and flatters the result.) Requires `AssemblyMetadata("IsTrimmable", "True")` on the ObjectOutput
assembly — ILLink copies non-trimmable assemblies wholesale and silently ignores their
substitutions, and netstandard TFMs cannot use `<IsTrimmable>`.

### JSON and YAML emitters

`JsonWriter` and `YamlWriter` share one descriptor walk, so the two formats agree below
the top level; `JsonString.Quote` serves both, since a YAML double-quoted scalar accepts
JSON's escape set. `YamlWriter` writes block-style YAML 1.2 directly — no YAML library. It walks nested
values through `IObjectDescriptor` (via `RuntimeObjectDescriptor.For` until the source
generator supplies descriptors), so `[ObjectOutput]` ordering applies at every depth,
not just the root. Line breaks are written as literal `\n`, never `TextWriter.NewLine`,
so output is platform-independent.

`PlainScalar.IsSafe` decides quoting. It rejects anything either YAML 1.1 (PyYAML, yq,
Psych) or YAML 1.2 core (YamlDotNet) would resolve as a non-string, because the consumer
is unknown at emit time. Uncertainty must always resolve to quoting — the failure mode is
ugly output, never a wrong-typed value. Measured cost: ~3% unnecessary quoting over a
~17k-string adversarial + fuzz corpus, verified in `YamlRoundTripTests` against YamlDotNet
as an independent oracle (a test-only dependency).

### Serilog Integration

The Serilog logger is created lazily inside a DI factory (`ILoggerProvider` singleton).
At resolution time, `ParseResult` and `IConfiguration` are available, so verbosity
and `ReadFrom.Configuration` work without a `LoggingLevelSwitch`. No middleware needed
for logging — the level is baked into the logger at creation time.

## Key Types

- `IToolBuilder` — public interface for the builder (Run, RunAsync, AddMiddleware, ConfigureServices)
- `ToolBuilder` — concrete builder, owns `IServiceCollection`, `IConfigurationManager`
- `CommandTreeNode` — lightweight model describing the command tree, merged via `ApplyTo(Command)`
- `SubcommandArgumentGuard` — keeps a command's positional arguments to the values meant for
  them: no parent command's inputs (parsing and help), no unrecognized options
- `ArgumentDefinition<T>` / `OptionDefinition<T>` — type-safe descriptors that `Create()` fresh S.CL symbols
- Generated `{SafeName}.Action` — `AsynchronousCommandLineAction` nested in the
  per-command umbrella static class
- `InvocationContext` — passed through middleware: Services, ParseResult, CommandType,
  InvocationResult, ExitCode, CancellationToken
- `ICommandExecutor` / `DefaultCommandExecutor` — runs middleware chain + finalization
- `ICommandInvocationResult` / `ICommandInvocationResult<T>` — wraps command return
  values for streaming enumeration (used by ObjectOutput)
- `YamlWriter` / `JsonWriter` / `PlainScalar` / `JsonString` — in-house emitters, the YAML
  quoting rule, and the shared string escaper
- `ObjectDescriptorRegistry` — where generated descriptors register (base package)
- `ObjectDescriptorGenerator` — emits `IObjectDescriptor` per command output type
- `VerbosityOptions` — public static option definitions for `--verbosity`/`-v`/`-q`
- `IPersistentConfigurationProvider` — `IConfigurationProvider` + `Save` (`Set` is
  already on `IConfigurationProvider`); the writable-source contract.
  `IConfiguration.Update(scope, cp => …)` resolves the writable provider for one
  `ConfigurationScope` (via the scoped source, even behind a host's chained provider)
  and persists deterministically. Concrete writers live in the Tool package:
  `JsonPersistentConfigurationSource` / `YamlPersistentConfigurationSource`
  (`FileConfigurationProvider` + `Save`), surfaced as `AddPersistentJsonFile` /
  `AddPersistentYamlFile` and the `AddJsonOverrides` / `AddYamlOverrides` helpers.
  `Save` is a minimal edit via `Json`/`YamlConfigurationEditor`: only changed keys
  are patched (comments/whitespace/order kept verbatim; tokens are captured with
  their trivia and re-emitted); array→object rewrite when an array gains a
  non-positional key; fresh write only for a new/uneditable file

## Workflow

- **Always keep docs and tests up to date** when making changes. Every behavioral
  change, new feature, or refactoring must be reflected in the relevant docs under
  `docs/` and covered by tests before committing. Do not defer this to a separate step.
- **Fold review changes into the commit they belong to** instead of piling
  follow-up commits on top. The branch under review may already contain several
  logical commits, and a fix often belongs to a deeper one — pick whatever git
  workflow gets the change into the right commit, then force-push with
  `--force-with-lease`. For tip-of-branch fixes, `git commit --amend` is
  enough. For deeper commits, stage the change and run
  `git commit --fixup=<sha>` followed by
  `GIT_SEQUENCE_EDITOR=true git rebase --autosquash <upstream>` — the env var
  short-circuits the editor so the rebase runs non-interactively (this is the
  Claude-friendly substitute for `git rebase -i --autosquash`, which is
  blocked because `-i` requires a TTY). The goal is that each commit on the
  branch stays self-contained; how you get there is up to you.
- Build and test: `dotnet test src/triaxis.CommandLine.sln` and
  `dotnet build examples/Examples.sln`.

## Dependencies

- **Base**: System.CommandLine, M.E.DependencyInjection, M.E.Configuration, M.E.Logging
  (System.Text.Json moved to Tool — nothing in the base package used it)
- **ObjectOutput**: + M.E.Options, M.E.DI.Abstractions — no JSON or YAML dependency at all,
  both formats are emitted directly
- **Serilog**: + Serilog, Serilog.Extensions.Logging, Serilog.Sinks.Console,
  Serilog.Settings.Configuration
- **Tool**: + M.E.Configuration.Json, M.E.Configuration.EnvironmentVariables,
  M.E.FileProviders.Physical, YamlDotNet (YAML config source + persistent editor;
  previously inherited transitively from ObjectOutput); references Serilog + ObjectOutput. The persistent
  JSON/YAML writers reuse System.Text.Json and the Tool package's own YamlDotNet
  reference — no extra dependency
