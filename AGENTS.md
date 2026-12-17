# AGENTS.md

Repo level notes for anyone, human or agent, working in this repo.

## What this repo is

Application settings kept in a Nucleus table and layered over the configuration, so the stored
value wins over environment variables and `appsettings.json`, plus an editor. Two packages that
version and release together:

| Package | Source | Role |
| --- | --- | --- |
| `TFM.Nucleus.Data.Settings` | `src\TFM.Nucleus.Data.Settings` | Entity, configuration source, snapshot, manager, refresh. No ASP.NET Core. |
| `TFM.Nucleus.Data.Settings.AspNetCore` | `src\TFM.Nucleus.Data.Settings.AspNetCore` | The editor: JSON API, tag helpers and their script, Blazor components. |

Built on the TFM NuGet package scaffold. The layout, the MSBuild property split, the version
schema and the workflows are the shared TFM standard and are documented in `docs/`.

## Architecture

**Copying a value in** (`SettingChange.FromConfiguration`, `SettingField.CanCopy`; 2026-12-14): a
change may ask for the value the setting has in the other configuration sources instead of
carrying one. `SettingsManager.FromOtherSources` reads it from every provider but this package's
own, the last one that has it winning and each list index resolved on its own, as the configuration
reads them. It exists so a secret in an environment variable can be stored without the editor ever
holding it; both editors (the script and the Blazor component) offer it as "Copy to {scope}" where
`CanCopy` is set, which is only when the value comes from another source and the scope being
edited does not store the setting. Never implement it by sending the value to the client and back.

A configuration source normally loads while the host builder runs, before a container exists, so
it cannot use the host's `IObjectDataManager`. `NucleusSettingsConfigurationSource` is therefore
deferred: added last (so it wins), empty until `SettingsManager.LoadAtStartupAsync` fills it, which
`LoadNucleusSettingsAsync` or the hosted `SettingsRefreshService` calls. Binding needs no per-type
wiring; `AddSection<T>` is editor metadata only.

A setting is stored per scope (`SettingScope`: a `SettingScopeKind` of Database, Application,
Named or User, and a key). `Setting` is the one entity: `ScopeKind`, `ScopeKey` (empty, the
application's name, the scope's name or the user's ID, lower-cased), `Name` (the configuration
path), `UniqueKey` (`{kind}|{scopeKey}|{name}` lower-cased, the unique index, because configuration
paths ignore case), `Value` and `IsSecret`. User beats Named beats Application beats Database.

`NucleusSettingsConfigurationProvider` holds the `SettingsSnapshot`: one `SettingsLayer` per scope
the process applies (`ISettingsManager.Scopes`: database, application, then each name in
`NamedScopes`), widest first, and `Effective`, the layers laid over each other, which is what
`IConfiguration` reads. One query loads it: at the first load, at the refresh every
`RefreshInterval`, and after a save to one of those scopes. `Replace` swaps it in and raises a
reload only when a layer differs.

A user, or a named scope not listed, cannot be in the process's configuration. `ScopeCache` reads
such a scope once (single flight, without a caller's token), keeps it for `RefreshInterval` with
lazy expiry, evicts the least recently used past `ScopeCacheSize`, and forgets it when this
process saves to it. `ScopedSettings` (`IScopedSettings`, from `ISettingsManager.ForAsync`) is a
scope's view: `Below` (the wider scopes' rows), `Own` and `Merged`, over a
`LayeredConfigurationProvider` that reads every other provider in place. A process scope's view is
a level (nothing more specific above it); an on-demand scope's sits over the whole snapshot. A
view is rebuilt when the snapshot it was built over is no longer current.

`SettingsManager.SaveAsync` turns changes into rows of one scope (a list is rewritten whole as
`Key:0`, `Key:1`, ...), validates them, writes them in one `CreateContextAsync<Setting>`
transaction ended with `CommitAsync`, and refreshes that scope only. Validation binds the scope's
view with the changes applied onto an instance from the host's `IOptionsFactory<T>`, then runs
data annotations and the registered `IValidateOptions<T>`. A save to a User scope is refused
(`NotUserEditable`) unless the path was opened with `UserEditable`, and always for a secret; the
entity's own `Validate` refuses a secret in a User scope too.

A secret's stored form comes from `ISettingProtector` (public: `CanProtect`, `Protect`,
`Unprotect`, each given the row's unique key). `SettingProtector`, internal, is the default: it
encrypts with AES-256-GCM under `EncryptionKey` and authenticates the unique key with it.
`AddNucleusSettings` registers it with `TryAdd`, so a protector the host registered first is the
one used and a host that registers none is unchanged. The manager resolves the protector at the
first secret, not in its constructor, so a host with no secret never builds one and a malformed
key is reported by the save that needs it. It calls the protector only through its own `Protect`
and `Unprotect`, which turn anything a host's protector throws that is not a `SettingsException`
into one (`Unavailable`, `DecryptFailed`), so `ContinueWhenUnavailable` and the editor's status
mapping need not know whose protector it is. `SettingsReflection` describes an options class once per section (`FieldTemplate`); the field
an editor sees (`SettingField`) adds the effective value and the source, found by asking the
configuration root's providers in reverse.

The administrators' API (`SettingsEditorController`, `{RoutePrefix}/_manage`) takes a `scope`
(`SettingScope.TryParse`, which never reads a user) and sits behind
`SettingsEditorAuthorizationFilter`: no policy is 404, a write needs the `X-TFM-Nucleus-Settings`
header (the CSRF defence), and the script is served from the same gate. A user's own API
(`UserSettingsController`, `{RoutePrefix}/_me`) sits behind `UserSettingsFilter`: 404 when nothing
is opened to users, a challenge when `IUserProvider.Get()` is null, and the scope is always that
user's. `EditorApi` is what the two share: the wire format (its own JSON options, whatever the
host's controllers use), the script and the status mapping. `SettingsEditorRouteConvention` mounts
both.

`IUser` and `IUserProvider` are Nucleus's (`TFM.Nucleus.Abstractions`). `ClaimsUserProvider` is the
default the editor registers with `TryAdd`: the request's principal through `ClaimsUser.From`,
which needs a subject claim that is a Guid. The Blazor components (`_Settings\`) call
`ISettingsManager` directly; the administrators' ones check the policy through
`SettingsEditorAccess`, again before every save, and `UserSettings` resolves the user (the
provider, else the circuit's authentication state through the same claims mapping) and cascades a
`UserSettingsScope` to the `SettingsSection` below it.

## Build and test

```powershell
dotnet build --configuration Release
dotnet test  --configuration Release --no-build
```

Restore needs `GITHUB_USER` and `GITHUB_TOKEN` in the environment because `nuget.config` reads
the GitHub Packages credential from them. See `docs/publishing.md`.

Warnings become errors only when `ContinuousIntegrationBuild=true`. To reproduce what CI enforces:

```powershell
dotnet build --configuration Release -p:ContinuousIntegrationBuild=true
```

`SettingsTests` runs once per provider through `TFM.Nucleus.Testing`: SQL Server and PostgreSQL
when configured (user secrets id `tfm-nucleus-integrationtests`), SQLite always, on a temp file
when none is configured. Each test has an application name and a section name of its own, so runs sharing a
database do not meet. The editor tests run a real host on the test server over a SQLite temp file;
bunit drives the components.

## Deviations from the scaffold

- `samples\Settings.Sample`, a runnable site, is in the solution and is not packable.
- The store tests use `Xunit.SkippableFact`, because xunit 2 has no dynamic skip.
- "Never refuse to start a host over configuration" does not hold for the first load: a failed
  load stops the host unless `ContinueWhenUnavailable` is set. Reason: these are core settings
  (payment switches, gateway secrets), and running on what is left in the environment is worse
  than not starting. The refresh, by contrast, never takes the host down.

## Rules

- **Reference only the Nucleus contracts.** `TFM.Nucleus.Abstractions` and `TFM.Nucleus`, never
  `TFM.Nucleus.Data` or a provider, in either shipping package. Tests and the sample may.
- **A user's scope comes from who is signed in, never from a request.** `SettingScope.TryParse`
  does not read a user, and `_me` takes no scope or user parameter. Keep it that way.
- **User scope holds only what the host opened, and never a secret.** The manager refuses it and
  so does `Setting.Validate`.
- **Nothing but the load, the refresh, a save and the first read of an on-demand scope reads the
  database.** A new read path goes through the snapshot or `ScopeCache`.
  `Reads_binds_and_editor_views_never_reach_the_database` and
  `A_users_settings_are_read_once_and_then_kept` pin it.
- **A secret's value never leaves the server.** No `SettingField`, API response, rendered markup
  or log line carries it. Tests assert this for the API and the components; keep them when the
  surface grows. The Nucleus object log and audit included: `Setting.Value` is
  `[AbbreviatedLogging]`, so a save records that the value changed and never the value (a secret
  would land there as its ciphertext). This applies to every row, secret or not, because an
  attribute is per column; `SettingLoggingTests` pins it.
- **The script has no dependencies and never assigns markup.** No npm, no build step, no
  `innerHTML`; every node through `el()`. A test scans the embedded script for it.
- **The package's own sections are reserved.** `TFM:Nucleus:Settings` and
  `TFM:Nucleus:SettingsEditor` are never stored, or the editor could change its own key or policy.
- **Do not move a shared property into a csproj.** The three level props split (repo, `src`,
  `tests`) is the standard. A csproj carries package identity, description, tags, dependencies
  and nothing else.
- **Do not hardcode a version anywhere.** `VersionMajor` in `Directory.Build.props` is the only
  version value in the repo. CI supplies the rest. See `docs/versioning.md`. The Nucleus version
  in the csproj files is a dependency floor, moved together with `NucleusTestVersion`.
  It must be a Nucleus release that has `IUser` and `IUserProvider`.
- **Keep the workflow files free of configuration.** They are byte identical in every TFM package
  repo and read what they need from `Directory.Build.props` at run time.
- **Examples are hypothetical.** No document, comment, test or message names a real application,
  site, customer or server.
- **Update this file and `README.md` in the same commit** as any change to the layout or the
  public surface. The README is packed into both packages, so its links are absolute.
