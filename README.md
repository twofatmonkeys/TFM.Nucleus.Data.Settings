# TFM.Nucleus.Data.Settings

Application settings kept in a [Nucleus](https://github.com/twofatmonkeys/Nucleus) table and
layered over the configuration, so the stored value wins over environment variables and
`appsettings.json`. Every options class bound from configuration reads the database first, with
no change to how it is bound, and an editor lets an administrator change a setting in the
application instead of in the container's environment.

| Package | What it is |
| --- | --- |
| `TFM.Nucleus.Data.Settings` | The stored settings: the configuration source, the snapshot, the manager an editor uses. No ASP.NET Core. |
| `TFM.Nucleus.Data.Settings.AspNetCore` | The editor: tag helpers over a small JSON API for a Razor page, and Blazor components. |

Both reference only the Nucleus contracts (`TFM.Nucleus.Abstractions` and `TFM.Nucleus`). The
contracts must be a Nucleus release that has `IUser` and `IUserProvider`. The
host brings `TFM.Nucleus.Data` and a provider package, so the settings live in whichever database
the application already uses: SQL Server, PostgreSQL or SQLite.

Published to GitHub Packages under the `twofatmonkeys` organisation, for `net8.0` and `net10.0`.

## Quick start

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddNucleus();
builder.Services.AddNucleusData();
builder.Services.AddNucleusSqlServerDataProvider();

builder.Services.AddOptions<ShopOptions>().BindConfiguration("Shop");

// After AddNucleusData, and after every other configuration source, so the stored value wins.
builder.AddNucleusSettings()
    .AddSection<ShopOptions>("Shop")
    .AddSection<MailOptions>("Mail", mail => mail.Secret(o => o.ApiKey).RequiresRestart())
    .AddEditor(editor => editor.AuthorizationPolicy = "Administrators");

var app = builder.Build();

await app.Services.GetRequiredService<IObjectDataManager>().InitializeDataProviderAsync();
await app.Services.LoadNucleusSettingsAsync();   // before anything reads a stored option

app.MapControllers();                            // the editor's API
app.Run();
```

`AddSection` only tells the editor about an options class. Binding needs nothing: once the
settings are loaded, every `BindConfiguration`, `Configure<T>(section)` and direct `IConfiguration`
read sees the stored value first, whether its section is registered or not.

## What stays in the environment

The stored settings arrive when `LoadNucleusSettingsAsync` runs (or when the host starts, if it is
not called), so anything read before that cannot come from the database:

- the database connection Nucleus itself uses;
- `TFM:Nucleus:Settings:EncryptionKey`, the one secret that replaces the others. A host that
  registers its own `ISettingProtector` (see [Secrets](#secrets)) does not set it, and keeps here
  whatever that protector needs to reach its key instead;
- anything read while services are registered, or read straight from `Environment`. Move those
  reads to `IConfiguration` or an options class and they can be stored like the rest.

List such sections in `ReservedSections` so they can never be stored by mistake:

```csharp
builder.AddNucleusSettings(settings => settings.ReservedSections.Add("Shop:Database"));
```

## Scopes

The same setting can hold a different value in each of four scopes, and the most specific wins:

| Scope | Applies to | How it is read |
| --- | --- | --- |
| `Database` (the default) | Every application on the database | In the application's configuration |
| `Application` | This application, by `ApplicationName` | In the application's configuration |
| `Named` | A set of values under a name of your choosing: an environment, a tenant, a region | In the configuration when the name is listed in `NamedScopes`; on demand otherwise |
| `User` | One user, by `IUser.ID` | On demand |

User beats Named, Named beats Application, Application beats Database, and all of them beat
environment variables and `appsettings.json`. Several listed named scopes apply in the order
listed, the later over the earlier.

The first three are in `IConfiguration`, so every options class sees them with no code change:

```csharp
builder.AddNucleusSettings(settings => settings.NamedScopes.Add("staging"));
```

A user, or a named scope chosen per request, cannot be: the configuration holds one value per
process. Ask for the settings as that scope sees them:

```csharp
IScopedSettings mine = await settings.ForAsync(SettingScope.User(user), ct);   // or SettingScope.Named("tenant-a")
ShopOptions shop = mine.Get<ShopOptions>("Shop");   // that scope's rows over everything else
```

A user can only store a setting the host has opened to users, and never a secret:

```csharp
.AddSection<ShopOptions>("Shop", shop => shop.UserEditable(o => o.PageSize))   // or .UserEditable() for the whole section
```

Who the user is comes from `IUserProvider`, the contract in `TFM.Nucleus.Abstractions` (see
[Users](https://github.com/twofatmonkeys/Nucleus/blob/master/docs/guide/users.md)). The editor
package registers a default that reads the signed-in principal's claims and needs its subject
claim to be a Guid; a host with its own sign-in registers its own provider and that one is used.

## The database is not read per setting

The loaded rows are one snapshot in memory, and it answers every configuration read, every
options bind and every editor page view. The database is read in three places only:

1. the first load;
2. a refresh every `RefreshInterval`, five minutes by default, which is how an edit made by
   another instance arrives. A refresh that finds nothing new raises no reload, and one that
   fails keeps the values already loaded and tries again at the next interval;
3. straight after a save made in this process, so an administrator sees their change at once.

A scope read on demand (a user, or a named scope that is not listed) is read once, by whoever
asks first, and kept in memory for `RefreshInterval`. It is read again only when it is next asked
for after that, so a user who is not active costs no queries, and a save to a scope refreshes
that scope alone. At most `ScopeCacheSize` such scopes are kept; the least recently used goes
first.

`IOptionsMonitor<T>` and `IOptionsSnapshot<T>` pick a change up when the snapshot changes.
`IOptions<T>` is read once per process, so a section consumed that way applies at the next
restart; register it with `.RequiresRestart()` and the editor says so.

## Options

Bound from `TFM:Nucleus:Settings`, which is reserved and so always comes from the other sources.

| Option | Default | |
| --- | --- | --- |
| `ApplicationName` | the Nucleus application name, else the entry assembly's | The name the Application scope's rows are stored under. Case is ignored. |
| `NamedScopes` | none | The named scopes read into the configuration, in order. |
| `ScopeCacheSize` | `1000` | How many scopes read on demand are kept in memory. |
| `EncryptionKey` | none | 32 bytes, base64. Needed only once a secret is stored, and read only by the default protector. |
| `RefreshInterval` | `00:05:00` | Also how long a scope read on demand is kept. Zero or less turns the refresh off, and keeps such a scope until this process saves to it. |
| `ContinueWhenUnavailable` | `false` | See below. |
| `ReservedSections` | none | Sections that are never stored or shown. |

**When the settings cannot be loaded** the host does not start: an application whose payment
switches and gateway secrets moved to the database must not run on what is left in its
environment. Set `ContinueWhenUnavailable` to log the failure once and run on the other sources
until a refresh succeeds; a stored secret that cannot be decrypted is then left out instead of
stopping the load.

## Secrets

A property marked `.Secret(o => o.ApiKey)`, or carrying `[DataType(DataType.Password)]`, is
protected at rest. The application reads the value in the clear through its options as usual. No
editor response ever carries it, or its stored form: a secret reports only whether it is set, and
is replaced or cleared, never shown.

By default a secret is encrypted with AES-256-GCM under `EncryptionKey` and bound to its row, so
a ciphertext copied to another row does not decrypt.

A host that keeps its keys elsewhere (a key vault, the platform's data protection) registers its
own `ISettingProtector`, and needs no `EncryptionKey`. The default is added only when none is
registered, so register yours **before** `AddNucleusSettings`:

```csharp
builder.Services.AddSingleton<ISettingProtector, VaultSettingProtector>();
builder.AddNucleusSettings();
```

| Member | |
| --- | --- |
| `CanProtect` | Whether a secret can be protected now. When false, a save that holds a secret is refused before anything is written. |
| `Protect(uniqueKey, value)` | The form to store. `uniqueKey` identifies the row: bind it into the stored form, so a value copied to another row does not unprotect. |
| `Unprotect(uniqueKey, stored)` | The value in the clear. Throw a `SettingsException` of kind `DecryptFailed` when the stored form cannot be read; anything else it throws is reported as one. |

The protector is a singleton, called from several threads, and both methods are synchronous and
run while the settings load, so one whose key lives in a remote store fetches it once and keeps
it. It is first asked for when the first secret is read or stored.

Changing the protector does not rewrite the secrets already stored. Either the new one reads the
old form as well, or each secret is saved again.

## The editor

Nothing is reachable until `AuthorizationPolicy` names a policy: the API answers 404 and the tag
helpers and components render nothing. The host defines the policy. Editor options bind from
`TFM:Nucleus:SettingsEditor`, which is reserved, so the editor cannot change who may use it.

**On a Razor page** (the host calls `MapControllers()`; Bootstrap 5 on the page, or its own class
names through `CssClasses`):

```cshtml
@addTagHelper *, TFM.Nucleus.Data.Settings.AspNetCore

<settings-editor />                                    @* every registered section, with a scope picker *@
<settings-editor sections="Shop:Cart,Shop:Checkout" /> @* only these, in this order *@
<settings-editor scope="named:staging" />              @* pinned to one scope: database, application or named:<name> *@
<settings-section name="Shop:Cart" />                  @* one section's form, in a page of your own *@
<user-settings />                                      @* the signed-in user's own values *@
```

The tag helpers start a small dependency-free script, served by the editor's own API from behind
the same policy, so the host needs no static files and no build step. A script does not run
inside an interactive Blazor circuit; use the components there.

**In Blazor** (interactive server):

```razor
<SettingsEditor />
<SettingsEditor Sections="@(new[] { "Shop:Cart", "Shop:Checkout" })" />
<SettingsEditor Scope="SettingScope.Named(&quot;staging&quot;)" />
<UserSettings />

<SettingsSection Name="Shop:Cart">
    <FieldTemplate Context="setting">
        <label for="@setting.InputId">@setting.Field.Label</label>
        <input id="@setting.InputId" @bind="setting.Value" />
    </FieldTemplate>
</SettingsSection>
```

The administrators' editor edits one scope at a time: the database's, the application's, or a
named one. It offers the scopes the application reads unless the page pins one; the API takes any
named scope. A scope is shown as a level: its own rows over the wider scopes, without the more
specific ones, and a setting that a more specific scope also stores says so, because the value
saved here is then not the one the application reads.

`<user-settings />` and `<UserSettings />` are a user's own page: the settings opened to users,
stored for whoever is signed in. They talk to `{RoutePrefix}/_me`, which is gated by there being a
signed-in user and not by the administrators' policy. The scope is always the caller's own; no
request names a user. With nothing opened to users, `_me` does not exist.

Each setting shows its effective value, the class's own default, and where the value comes from:
the scope that stores it, another configuration source by name, or the default. A save is validated first: the
changed values are bound to the options class and checked against its data annotations and every
registered `IValidateOptions<T>`, and a refused save writes nothing. Clearing a stored value
deletes the row, so the environment or the default applies again.

The section filter limits what a page shows. Anyone who holds the policy can still ask the API for
any registered section, so the filter is a layout choice, not a permission.

`ISettingsManager` is the same surface for a page of the host's own design: `Sections`, `Scopes`,
`GetSectionAsync(name, scope)`, `SaveAsync(section, changes, scope)`, `ForAsync(scope)` and
`ReloadAsync()`. The scope defaults to the database's.

## Known limits

- A stored list replaces a list from another source, or from a wider scope, index by index, as
  configuration layering does. A stored list shorter than the one below it leaves that one's tail.
- Only this application's own Application scope can be edited, and the default user provider knows
  only the signed-in user: `GetAsync(id)` answers for nobody else.
- The editor cannot store an empty string: an emptied field clears the stored row.
- **Copy to {scope}.** A setting whose value comes from another configuration source (an environment
  variable, a settings file) and is not stored in the scope being edited has a "Copy to {scope}"
  button where a stored one has "Clear stored value". It stores that value in the scope, so the
  setting can then be removed from the environment: the way to move a new environment's first-run
  values into the database without typing them again. The server reads the value where it saves it
  (`SettingChange.Copy(key)`, or `fromConfiguration: true` in the editor's API), so **a secret is
  copied without ever being shown or sent to the browser**. A list is copied whole. It is not offered
  for a user's own settings.
- An edit made by another instance, or straight in the table, is seen at the next refresh (for a
  scope read on demand, the next time it is asked for after `RefreshInterval`), not at
  once. There is no change subscription.

## Build and test

```powershell
dotnet build --configuration Release
dotnet test  --configuration Release --no-build
```

The store tests run once per provider through `TFM.Nucleus.Testing`: SQL Server and PostgreSQL
when their test database is configured, and SQLite always. The editor tests need no
configuration. `samples\Settings.Sample` is a site with both editors over a SQLite file.
