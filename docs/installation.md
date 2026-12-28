# First installation

The order of a first installation of Themis, from an empty machine to a posted document, a closed period and a backup. Each step links
to the section that explains it.

**What this page is not.** It sets up a trial on one machine, with the test identity provider and the placeholder passwords of the
repository. It is not the operations guide: that guide (a backup routine, monitoring, upgrades, hardening) is still owed before the first
production installation. The last two sections say what a server of your own needs and what nobody has tried.

Every command block up to step 13 was run in this order on Linux with `bash`, on an empty PostgreSQL 19; section 14 was tried on the same
machine. Run them from the root of the repository, all in one terminal except step 4: later steps use the variables and helpers that
earlier ones set. If a command prints a refusal (`"status":4xx`), stop there; the steps after it depend on it.

## 1. Tools and values

Install the .NET SDK that `global.json` names, Docker with the compose plugin, `git`, `curl` and `jq`. For Podman, see
[development.md](development.md#podman). Make a folder outside the repository for the files of the installation, which hold personal data:

```bash
export WORK=~/themis-installation
mkdir -p "$WORK" && chmod 700 "$WORK"
```

Everything named or numbered in the examples is test data. Before you use Themis for real, replace at least these:

| Value on this page | Replace with |
|---|---|
| The password `themis` of the four database login roles | Passwords of your own, one per role (step 2) |
| The password `postgres` of the database superuser | `compose.yaml` fixes it, and the database listens on this machine only. For real use, a database server of your own with a superuser password of your own (section 14) |
| Keycloak at `localhost:8080`, its realm, the users `clerk` and `preparer`, the secret `themis-dev-secret` | Your own identity provider and users (section 14) |
| `bootstrap.json`: installation, company, administrator | Your own. The company's code can never change, and its currency, country, organisation number and time zone are fixed from the first posting |
| Accounts, number series, posting rules, items | Those your finance and master data owners decide |

## 2. Start the database and the identity provider

```bash
docker compose up -d --wait postgres
docker compose up -d keycloak
```

On its first start the database creates the roles and gives the four login roles the password `themis`. To set other passwords, export
`THEMIS_MIGRATOR_PASSWORD`, `THEMIS_APP_PASSWORD`, `THEMIS_REPORTING_PASSWORD` and `THEMIS_INVARIANT_PASSWORD` before this first start, and
put them where the commands below say `themis`: `Password=themis` in steps 3, 6 and 10, `PGPASSWORD=themis` in step 9, and one more variable in step 4.
Starting again on an empty database: [development.md](development.md#the-local-stack).

## 3. Create the tables

```bash
export THEMIS_MIGRATOR_CONNECTION="Host=localhost;Port=5432;Database=themis;Username=themis_migrator;Password=themis"
dotnet run --project src/Themis.Migrator
```

**Do not add `--fixture milestone-1`.** It loads test data, and a database that holds it can never be bootstrapped (step 6). The migrator
ends with exit code 0 when everything is applied; the other codes are in [development.md](development.md#migrator-and-host).

## 4. Start the application

In a second terminal, and leave it running. **If you set a password of your own for `themis_app`, export it in this terminal first**; without this the
application uses `themis`, and the check below answers `Unhealthy`:

```text
export ConnectionStrings__Themis="Host=localhost;Port=5432;Database=themis;Username=themis_app;Password=<your password>"
```

Then start it:

```bash
dotnet run --project src/Themis.Host
```

Back in the first terminal, this answers `Healthy` once the application reaches the database:

```bash
curl -s --retry 30 --retry-delay 1 --retry-connrefused http://localhost:5080/health/ready; echo
```

The API reference is at <http://localhost:5080/scalar>.

## 5. Sign in

Themis has no users of its own at this point, and it never handles passwords: the identity provider signs people in, and Themis knows
them by the `sub` value in their token. Keycloak needs a while after its first start, so wait for it, then define two helpers:

```bash
curl -s -o /dev/null --retry 60 --retry-delay 2 --retry-all-errors --fail \
  http://localhost:8080/realms/themis/.well-known/openid-configuration && echo "Keycloak is ready"

# token <user>: signs a test user in. The password of the test users is their name.
token() {
  curl -s -X POST http://localhost:8080/realms/themis/protocol/openid-connect/token \
    -d grant_type=password -d client_id=themis-api -d client_secret=themis-dev-secret \
    -d username="$1" -d password="$1" | jq -r .access_token
}

# sub <user>: the value Themis knows the user by.
sub() { token "$1" | jq -rR 'split(".")[1] | gsub("-"; "+") | gsub("_"; "/") | @base64d | fromjson | .sub'; }

sub clerk
sub preparer
```

Each `sub` prints one id. That value is also the user's **ID** in the Keycloak admin console. A token of this
realm expires after 300 seconds, so `token` takes a new one each time.

## 6. Bootstrap the installation and its administrator

```bash
cat > "$WORK/bootstrap.json" <<JSON
{
  "installation": { "code": "THEMIS-TEST", "name": "Themis test installation", "defaultLocale": "sv-SE" },
  "chartOfAccounts": { "code": "BAS", "name": "Test chart of accounts" },
  "company": {
    "code": "SE99",
    "legalName": "Example Fasteners Test AB",
    "organisationNumber": "555555-0000",
    "countryCode": "SE",
    "baseCurrency": "SEK",
    "timeZone": "Europe/Stockholm",
    "fiscalYearStartMonth": 1,
    "chartOfAccountsCode": "BAS",
    "taxRoundingLevel": "Line"
  },
  "administrator": { "externalSubject": "$(sub clerk)", "displayName": "Test Administrator" }
}
JSON

export ConnectionStrings__Themis="Host=localhost;Port=5432;Database=themis;Username=themis_app;Password=themis"
dotnet run --project src/Themis.Operator -- bootstrap "$WORK/bootstrap.json" \
  --operator-name "Test Operator" --reason "First set-up" > "$WORK/bootstrap-result.json"
cat "$WORK/bootstrap-result.json"
rm "$WORK/bootstrap.json"
```

The answer holds the ids of the company, the chart of accounts and the administrator, which the next steps read from
`bootstrap-result.json`. Until the bootstrap has run, every command answers 503 `installation_not_bootstrapped` and every read 403
`subject_unknown`. `installation_exists` means that the database is set up already, by a bootstrap or by the test fixture. More:
[development.md](development.md#bootstrap).

## 7. Users and roles

The administrator can manage users, roles and assignments, and nothing else, so this step comes before everything that follows. Every
change is a POST with three headers, here in full:

```bash
curl -s -X POST http://localhost:5080/v1/kernel/users \
  -H "Authorization: Bearer $(token clerk)" \
  -H "Idempotency-Key: first-user" \
  -H "Content-Type: application/json" \
  -d "{\"externalSubject\": \"$(sub preparer)\", \"displayName\": \"Test Preparer\", \"isServiceAccount\": false}" | jq .
```

The `Idempotency-Key` is any text you use for one request only: sending the same request again with the same key does nothing twice. A command on
an existing record also needs `If-Match` with the record's version. From here on a helper does that:

```bash
# api <user> GET <path>   or   api <user> POST <path> [body] [version]
api() {
  local body="$4"
  local args=(-s -X "$2" "http://localhost:5080/v1/kernel$3" -H "Authorization: Bearer $(token "$1")")
  if [ "$2" = POST ]; then
    [ -n "$body" ] || body='{}'     # a command without content is sent as {}
    args+=(-H "Idempotency-Key: $(date +%s)-$RANDOM$RANDOM" -H "Content-Type: application/json" -d "$body")
  fi
  [ -z "$5" ] || args+=(-H "If-Match: \"$5\"")
  curl "${args[@]}"
}

# create <user> <path> <body>: prints the id of the new record, or the refusal.
create() { api "$1" POST "$2" "$3" | jq -r '.id // error(tojson)'; }

COMPANY=$(jq -r .companyId "$WORK/bootstrap-result.json")
CHART=$(jq -r .chartOfAccountsId "$WORK/bootstrap-result.json")
ADMIN=$(jq -r .administratorUserId "$WORK/bootstrap-result.json")
PREPARER=$(api clerk GET /users | jq -r '.items[] | select(.displayName == "Test Preparer") | .id')
```

The bootstrap made a role for each kind of master data. Fiscal years, periods, settings and documents are in none of them, so make
three roles of your own. All permission codes are in [commands.md](commands.md); its first table holds the READ permissions.

```bash
FINANCE=$(create clerk /roles '{"code": "FINANCE_SETUP", "name": "Fiscal years and settings"}')
api clerk POST /roles/$FINANCE/set-permissions '{"permissions": ["FISCAL_YEAR.CREATE", "FISCAL_YEAR.READ",
  "FISCAL_PERIOD.SOFT_CLOSE", "FISCAL_PERIOD.REOPEN", "FISCAL_PERIOD.CLOSE",
  "SETTING.SET", "SETTING.CLEAR", "SETTING.READ"]}' 1 | jq -c .

PREPARE=$(create clerk /roles '{"code": "STOCK_PREPARER", "name": "Prepares stock documents"}')
api clerk POST /roles/$PREPARE/set-permissions '{"permissions": ["INVENTORY_ADJUSTMENT.CREATE",
  "INVENTORY_ADJUSTMENT.UPDATE", "INVENTORY_ADJUSTMENT.DISCARD", "INVENTORY_ADJUSTMENT.READ"]}' 1 | jq -c .

POST=$(create clerk /roles '{"code": "STOCK_POSTER", "name": "Posts stock documents"}')
api clerk POST /roles/$POST/set-permissions '{"permissions": ["INVENTORY_ADJUSTMENT.POST",
  "INVENTORY_ADJUSTMENT.REVERSE", "INVENTORY_ADJUSTMENT.READ"]}' 1 | jq -c .
```

Now assign them. Two people are the least that works: by default nobody posts a stock adjustment they created themselves
([four-eyes posting](development.md#four-eyes-posting)), and Themis refuses to give one person two permissions that conflict, such as changing posting
rules and posting (`segregation_of_duties_conflict`). Here `preparer` sets everything up and `clerk` posts; a real installation separates further.

```bash
TODAY=$(TZ=Europe/Stockholm date +%F)     # the date in the company's time zone
ROLES=$(api clerk GET /roles)

# assign <user id> <role code> <company id>
assign() {
  local role; role=$(jq -r --arg code "$2" '.[] | select(.code == $code) | .id' <<< "$ROLES")
  create clerk /role-assignments "{\"userId\": \"$1\", \"roleId\": \"$role\", \"companyId\": \"$3\", \"validFrom\": \"$TODAY\"}"
}

for role in ORGANISATION_OWNER CHART_OWNER ITEM_OWNER POSTING_PROFILE_OWNER FINANCE_SETUP STOCK_PREPARER; do
  assign "$PREPARER" "$role" "$COMPANY"
done
assign "$ADMIN" STOCK_POSTER "$COMPANY"
```

**A second company** (`POST /companies`) starts with no assignments, so even the person who created it gets 403 `out_of_scope` there. Let an
access administrator assign roles in the new company first. More: [development.md](development.md#users-roles-role-assignments-conflict-pairs-and-domain-owners).

## 8. Set the company up

The order matters: an item is refused until posting rules exist, and a posting until a fiscal year and a number series do.

```bash
YEAR=${TODAY%%-*}

SITE=$(create preparer /sites "{\"companyId\": \"$COMPANY\", \"code\": \"MAIN\", \"name\": \"Main site\"}")
WAREHOUSE=$(create preparer /warehouses "{\"companyId\": \"$COMPANY\", \"siteId\": \"$SITE\",
  \"code\": \"MAIN\", \"name\": \"Main warehouse\", \"isDefault\": true}")

STOCK_ACCOUNT=$(create preparer /accounts "{\"chartId\": \"$CHART\", \"accountNumber\": \"1460\",
  \"name\": \"Inventory\", \"accountType\": \"Asset\", \"isControl\": true}")
ADJUSTMENT_ACCOUNT=$(create preparer /accounts "{\"chartId\": \"$CHART\", \"accountNumber\": \"4990\",
  \"name\": \"Inventory adjustments\", \"accountType\": \"Expense\", \"isControl\": false}")

# Numbers of the stock adjustments: IA-000001 and on. Without "prefix" they would be 000001 and on.
create preparer /number-series "{\"companyId\": \"$COMPANY\", \"documentType\": \"INVENTORY_ADJUSTMENT\",
  \"prefix\": \"IA-\", \"padding\": 6, \"startNumber\": 1, \"seriesScope\": \"Continuous\"}"

FISCAL_YEAR=$(create preparer /fiscal-years "{\"companyId\": \"$COMPANY\", \"code\": \"$YEAR\", \"startDate\": \"$YEAR-01-01\",
  \"months\": 12, \"journalEntryPrefixTemplate\": \"JE{fiscal_year}-\", \"journalEntryPadding\": 6}")

create preparer /item-posting-groups '{"code": "TRADE_GOODS", "name": "Trade goods"}'
create preparer /posting-profile-rules "{\"companyId\": \"$COMPANY\", \"accountRole\": \"INVENTORY\",
  \"accountId\": \"$STOCK_ACCOUNT\", \"validFrom\": \"$YEAR-01-01\"}"
create preparer /posting-profile-rules "{\"companyId\": \"$COMPANY\", \"accountRole\": \"INVENTORY_ADJUSTMENT\",
  \"accountId\": \"$ADJUSTMENT_ACCOUNT\", \"validFrom\": \"$YEAR-01-01\"}"

ITEM=$(create preparer /items "{\"companyId\": \"$COMPANY\", \"itemNumber\": \"BOLT-M8X40\", \"description\": \"Hex bolt M8x40\",
  \"itemType\": \"Stocked\", \"baseUnit\": \"H87\", \"lotTracking\": \"None\", \"itemPostingGroup\": \"TRADE_GOODS\",
  \"taxClass\": \"Standard\", \"costingMethod\": \"MovingAverage\", \"salesAllowed\": true, \"purchaseAllowed\": true}")
```

Each other document type needs a number series of its own before its first posting. More: [the company's
calendar and series](development.md#fiscal-years-periods-and-number-series), [posting rules](development.md#posting-profiles).

## 9. Post a first document

`preparer` creates an opening balance of 100 bolts at 1.50, and `clerk` posts it:

```bash
ADJUSTMENT=$(create preparer /inventory-adjustments "{\"companyId\": \"$COMPANY\", \"documentDate\": \"$YEAR-01-01\",
  \"postingDate\": \"$YEAR-01-01\", \"reasonCode\": \"OpeningBalance\", \"warehouseId\": \"$WAREHOUSE\",
  \"lines\": [{\"lineNumber\": 1, \"itemId\": \"$ITEM\", \"quantity\": \"100\", \"stockStatus\": \"Available\", \"enteredUnitCost\": \"1.50\"}]}")
api clerk POST /inventory-adjustments/$ADJUSTMENT/post '{}' 1 | jq '{status, documentNumber, version}'
```

The answer shows the status `Posted` and the number `IA-000001`. A posted document never changes; a mistake is
[reversed](development.md#reversal). Read the stock from the reporting view:

```bash
docker compose exec -T -e PGPASSWORD=themis postgres psql -h localhost -U themis_reporting -d themis \
  -c "SELECT company_code, item_number, warehouse_code, on_hand_total, stock_value FROM reporting.stock_by_warehouse"
```

The API has no route yet that reads stock, journal entries or a list of documents ([development.md](development.md#posting)).

## 10. Run the invariant check

```bash
export ConnectionStrings__InvariantCheck="Host=localhost;Port=5432;Database=themis;Username=themis_invariant;Password=themis"
dotnet run --project src/Themis.InvariantCheck; echo "exit code $?"
api clerk GET /invariant-runs/latest | jq .
```

It ends with `0 findings` and exit code 0. Nothing in Themis starts this check: schedule it, daily for example, before you close
periods. What a finding means: [operations-notes.md](operations-notes.md#the-invariant-check).

## 11. Close a period

A period is first closed softly, which still lets a user with a permission of its own post, and then for good. **A closed period
cannot be opened again**, so try this on test data. The first period of the year:

```bash
PERIOD=$(api preparer GET /fiscal-years/$FISCAL_YEAR | jq -r '.periods | sort_by(.startDate) | .[0].id')
api preparer POST /fiscal-periods/$PERIOD/soft-close '{}' 1 | jq -c .
api preparer POST /fiscal-periods/$PERIOD/close '{}' 2 | jq -c .
```

`close` is refused when the last invariant check found something (`invariant_check_failed`) or is older than 36 hours
(`invariant_check_stale`).

## 12. Take a backup

Stop the application first (Ctrl+C in the second terminal), then dump the database as the superuser, with the `pg_dump` of the database's
own container:

```bash
docker compose exec -T postgres pg_dump -U postgres -Fc themis > "$WORK/themis.dump"; echo "exit code $?"
docker compose exec -T postgres pg_restore --list < "$WORK/themis.dump" | head -n 12
```

Keep the file only when the exit code is 0. It holds personal data and everything else in the database. How to restore it, and what has been
tried: [operations-notes.md](operations-notes.md#backup-and-restore-what-was-tried). A backup nobody has restored is not a backup yet.

## 13. Start the application again

Start the application as in step 4. To stop everything and keep the data, stop the application and run `docker compose down`; step 2
starts it again.

## 14. On a server of your own

**The programs.** Build them once and copy the folders to the server, which then needs the ASP.NET Core runtime but no SDK and no
source:

```bash
for program in Migrator Host Operator InvariantCheck; do
  dotnet publish src/Themis.$program -c Release -o "$WORK/publish/$program"
done
```

Each runs as `dotnet Themis.<name>.dll` in its folder, with the same variables and arguments as above.

**The database.** On a PostgreSQL server without the compose stack, create the roles and set their passwords as a superuser before the migrator
runs. The commands are in [development.md](development.md#a-database-without-the-compose-stack). The bootstrap script closes PostgreSQL's large
objects in the Themis database only; other databases on the server are yours to close.

**The application** takes no setting from the development file outside Development. It needs these variables:

```bash
export ConnectionStrings__Themis="Host=<server>;Port=5432;Database=themis;Username=themis_app;Password=<from your secret store>"
export Identity__Authority="https://<your identity provider>/realms/<realm>"
export ASPNETCORE_URLS="http://localhost:5080"
dotnet Themis.Host.dll
```

- Without `ASPNETCORE_URLS` it listens on `http://localhost:5000`. The API reference at `/scalar` exists only in Development.
- The authority must use HTTPS unless `Identity__RequireHttpsMetadata` is `false`, which is for tests only.
- The token must name the audience `themis-api`, or what you set in `Identity__Audience`, and carry a `sub` claim. Everything else in it, roles
  included, is ignored.
- The application itself serves plain HTTP. Put your own HTTPS endpoint in front of it.

## 15. What is not covered

- A backup routine, monitoring, upgrades and hardening: the operations guide is still to be written. Until then,
  [operations-notes.md](operations-notes.md) says what the software does and what was tried.
- Not tried by whoever wrote this page: Windows, macOS, Podman, an identity provider other than the Keycloak of the compose stack, HTTPS, a server
  separate from the machine that built the programs, and a database of realistic size.
