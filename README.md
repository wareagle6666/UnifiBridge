# Unifi ( ubiquiti )Bridge

One REST API for UniFi Access, Protect, Network and Hotspot. Users are addressed by email, and policies, doors, WiFi networks and cameras by name, so you never have to look up an id. Ids work too.

## Set up

1. **Get the UniFi credentials.**
   - `ConsoleApiKey`: UniFi console, Settings > Control Plane > Integrations.
   - `AccessToken`: UniFi Access, Settings > General > Advanced. Give it view and edit rights for users, visitors, policies, credentials and spaces.
   - `Username` and `Password`: a local admin without two-factor sign-in. This covers the functions that the official API lacks. Without it, those calls use the API key, which some consoles refuse.
2. **Fill in `appsettings.json`,** or use environment variables such as `Unifi__AccessToken`. Every entry in `ApiKeys` needs a random key of at least 32 characters. Roles are `read`, `write` and `admin`.
3. **Trust the console certificate.** Put its SHA-256 fingerprint in `Unifi:CertificateSha256`. Access on port 12445 can have a different certificate, so list both. `AllowSelfSigned: true` is quicker but does not verify who you are talking to.
   `openssl s_client -connect 192.168.1.1:443 </dev/null | openssl x509 -noout -fingerprint -sha256`
4. **Turn on retries (optional).** Run `Database/setup.sql` in a SQL Server database and set `Sync:ConnectionString`. Leave it empty to run without a database.
5. **Start it:** `dotnet run`, then call `GET /api/status`. Each line should say `ok`.

Send your key as `X-Api-Key` on every call, and publish the API over HTTPS only, because it carries PINs and passwords.

## Users

Create a user with everything in one call. Only the names and email are required.

```http
POST /api/users
X-Api-Key: your-key
Content-Type: application/json

{
  "firstName": "Sara", "lastName": "Adel", "email": "sara@company.com",
  "pin": "482913",
  "licensePlates": ["ABC123"],
  "policies": ["Main Door"],
  "groups": ["Staff"],
  "services": { "wifi": ["Corp WiFi"], "vpn": ["Office VPN"], "evStations": [] },
  "sendInvitation": true
}
```

`PATCH /api/users/sara@company.com` takes the same fields, plus `"active": false` to block someone. Fields you leave out stay as they are. A list you send replaces the old list.

| Call | What it does |
|---|---|
| `GET /api/users?search=&active=&page=&pageSize=` | Search by name, email, employee number or plate |
| `GET`, `PATCH`, `DELETE /api/users/{email}` | Read, change or delete. Delete deactivates first, as UniFi requires |
| `PUT /api/users/{email}/pin` | Set the PIN: `{ "pin": "482913" }`. `DELETE` removes it |
| `POST /api/users/{email}/pin/generate` | Let UniFi pick a free PIN and return it |
| `PUT /api/users/{email}/license-plates` | Replace all plates: `{ "items": ["ABC123"] }` |
| `PUT`, `DELETE /api/users/{email}/license-plates/{plate}` | Add or remove one plate |
| `PUT /api/users/{email}/policies` or `/groups` | Replace all: `{ "items": ["Main Door"] }` |
| `PUT`, `DELETE /api/users/{email}/policies/{name}` or `/groups/{name}` | Add or remove one permission or group |
| `GET`, `PUT /api/users/{email}/services` | WiFi, VPN and EV access. `GET /api/services` lists the choices |
| `PUT /api/users/{email}/nfc-cards` | Assign a card: `{ "token": "..." }`. `DELETE .../nfc-cards/{token}` removes it |
| `POST /api/users/{email}/invitation` | Send the UniFi Identity invitation |
| `/api/groups`, `/api/groups/{name}/users`, `/policies`, `/services` | Manage groups and what they grant |

Plates are saved in capitals without spaces or dashes.

## Everything else

"CRUD" means `GET` list, `GET` one, `POST`, `PATCH` and `DELETE`. CRUD bodies use UniFi's own field names unless an example is shown. Network and Hotspot calls accept `?site=`.

| Area | Calls |
|---|---|
| Access | CRUD on `/api/access/policies`, `/schedules`, `/holiday-groups`, `/door-groups`, `/webhooks`, `/visitors` |
| Doors | `POST /api/access/doors/{name}/unlock`, `GET`/`PUT .../lock-rule` `{ "type": "custom", "minutes": 10 }`, `GET`/`PUT /api/access/emergency` `{ "lockdown": true }` |
| Visitors | `{ "firstName", "lastName", "from", "until", "doors": ["Front"], "pin", "licensePlates", "qrCode": true }` |
| WiFi | CRUD on `/api/network/wifi` `{ "name", "password", "enabled", "hidden", "guest", "clientIsolation", "network" }` |
| Networks, VPN | CRUD on `/api/network/networks` and `/api/network/vpn`. Change with `{ "enabled": false, "settings": { } }` |
| VPN people | CRUD on `/api/network/vpn-users` (L2TP and RADIUS) `{ "name", "password" }` and `/api/network/vpn/{server}/peers` (WireGuard) `{ "name", "publicKey", "ip" }` |
| Firewall and more | CRUD on `/api/network/firewall-policies`, `/firewall-zones`, `/acl-rules`, `/dns-policies`, `/traffic-lists` |
| Clients, devices | `PUT`/`DELETE /api/network/clients/{mac}/block`, `POST .../reconnect`, `POST /api/network/devices/{name}/restart`, `POST .../ports/{n}/power-cycle` |
| Site settings | `GET`/`PATCH /api/network/settings/{section}` |
| Vouchers | `POST /api/hotspot/vouchers` `{ "name": "Lobby", "minutes": 1440, "count": 10, "guests": 1 }`, `GET`/`DELETE .../{code}`, `DELETE ...?expired=true` or `?name=Lobby` |
| Edit a voucher | `POST /api/hotspot/vouchers/{code}/replace`. UniFi cannot edit vouchers, so this makes a new code and deletes the old one |
| Guests | `PUT`/`DELETE /api/hotspot/guests/{mac}` `{ "minutes": 60 }`, `POST .../extend`, `GET`/`PATCH /api/hotspot/settings` |
| Protect | `GET`/`PATCH /api/protect/cameras/{name}`, and the same for lights, sensors, chimes, viewers, sirens and the other device types |
| Cameras | `PUT .../recording` `{ "mode": "always" }`, `POST .../reboot`, `GET .../snapshot`, `GET`/`POST .../streams`, `POST .../ptz/{slot}` |
| Alarms, recorder | `POST /api/protect/arm`, `/disarm`, `/alarms/{trigger}`, `GET`/`PATCH /api/protect/nvr` |
| Anything missing | `/api/raw/access/{path}` or `/api/raw/console/{path}` sends any call to UniFi unchanged. Needs an `admin` key |

## Answers

| Status | Meaning |
|---|---|
| `200`, `201` | Done in UniFi |
| `202` | UniFi was unavailable. The change is queued: check `GET /api/sync/{syncId}` |
| `400`, `404`, `409` | Refused. `error` says why. `completedSteps` and `failedStep` show how far a user change got |
| `502`, `503`, `504` | UniFi had a problem and nothing was queued. If `outcomeUnknown` is true, check UniFi before trying again |

## How retries work

- UniFi stays the only source of truth. The database holds nothing but changes that could not be delivered, encrypted, and the content is erased once it is synced.
- Retries start after 30 seconds and slow down to one an hour, up to `Sync:MaxAttempts`. Changes to the same item run in order, so address a user the same way each time, by email or by id.
- Door unlocks, lock rules, emergency mode, vouchers, restarts, alarms and raw calls are never queued, because running them late could be unsafe or useless.
- `GET /api/sync?status=failed` lists problems. `POST /api/sync/{id}/retry` tries again and `DELETE /api/sync/{id}` cancels.
- Keep the `Sync:KeyPath` folder private and backed up. Queued changes cannot be read without it. Several copies of the API must share it.

## Good to know

- WiFi, networks, VPN, site settings, client blocking, guest tools, recording mode, camera reboot and recorder settings use UniFi's undocumented internal API. An update from UniFi can change it, so test after upgrading.
- User plates need UniFi Access 3.3.10 or later, and deleting users needs 3.1.30 or later.
- Passwords and private keys are removed from Network answers. The raw route does not remove them.
