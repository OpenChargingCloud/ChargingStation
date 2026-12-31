# ChargingStation

![The EV charging test environment, the charging station (CS) highlighted](docs/EVChargingTestEnvironment.svg)

One EV charging station, with a web interface in front of it: a C# HTTP
backend built on [Hermod](https://github.com/Vanaheimr/Hermod), and a frontend
of HTML, SCSS and TypeScript bundled by webpack and embedded into the
assembly - so the station is one binary to deploy and needs nothing installed
beside it.

Below it is [WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node): what
every one of these programs is before it is anything in particular - the log,
the configuration file, name resolution and the time, a certificate store, the
accounts, and the HTTP server with the web interface behind it. The vehicle of
[EV](https://github.com/OpenChargingCloud/EV) is one of those with a battery;
this station is one with EVSEs, a display on a port of its own, a server for an
app in the station's own network on a third port when it is given one, and the
OCPP nodes it connects to its back ends with.

Nothing is rendered on the server. The browser loads one bundle and talks to
the station over a JSON API and one Server-Sent Events stream.

```
  browser  ──  GET /                       the SPA stub and the bundle
           ──  POST /ext/login             the session cookie, from Hermod's HTTPExt API
           ──  GET  /api/v1/configuration  what the station is made of
           ──  GET  /api/v1/logs           what happened up to now
           ──  GET  /api/v1/events         and everything from now on (SSE)
```


## Running it

From the repository that has this one as a submodule
([ChargingStationCLI](https://github.com/OpenChargingCloud/ChargingStationCLI)):

```
dotnet run --project ChargingStationCLI
```

At the first start there are no accounts, so the station makes one up - `root`,
under `accounts/` beside the solution - and prints its password once:

```
  ┌─ First start: there were no accounts, so one was made up for you ─────────
  │  user      root
  │  password  QBDD77Lc7HseB-xORuuw8RpX
  │  It is shown here once and kept only as a hash. Write it down.
  └───────────────────────────────────────────────────────────────────────────
```

Then open http://127.0.0.1:2348/ and sign in. The accounts, their passwords,
their sessions and their API keys are Hermod's HTTPExt API, mounted under
`/ext` - the same one the CSMS signs in against.

Recommended for the first start: bring `root` your own SSH key, for the
command line over SSH -

```
dotnet run --project ChargingStationCLI -- --authorize-ssh-key root=C:\Users\you\.ssh\id_ed25519.pub
```

Without it, the first start makes up a key pair for `root` and prints its
private key once, below the box with the password, from
`-----BEGIN OPENSSH PRIVATE KEY-----` to the END line, to be saved as a file
only you can read. See
[ChargingStationCLI](https://github.com/OpenChargingCloud/ChargingStationCLI)
for signing in with it.

The command line itself - at the console and over SSH - is this library's:
`StationCLI` and the commands beside it in `CommandLine/`, among them
`evses`, how each EVSE stands right now and at what power a car is charging,
`testconnection <connection> [heartbeat|none]`, which makes a connection
that is written down once and says what happened and when (see "Trying a
connection" below), `querymodbus <evse> <function> <address> (<count> | <value> ...)
[unit <n>] [as <identity> | ephemeral | none] [new] [timeout <s>]`, which asks
the meter of an EVSE one Modbus request (see "Asking a meter" below), and
`restart`, `unlock` and `send`, what a running station
is told to do (see "Who may do what" below).
The station makes it for every session over SSH, so every program that runs a
station offers the same commands; a new one is a new file there, tested in
`ChargingStationTests`.

`--help` lists the rest: `--port`, `--any`, `--accounts <dir>`,
`--frontend <dir>`, `--config <file>`, `--verbose`, `--quiet`, `--no-trace`,
the display's `--kiosk-port` and `--no-kiosk`, the local app server's
`--local-app-port`, `--local-app-any` and `--no-local-app`, `--https` and
`--trusted-proxy` with theirs (see `web` under [Configuration](#configuration)),
and the `--v2g` family below.


## Building

`dotnet build` builds the frontend too: the `ChargingStation.csproj` runs
`npm ci` (only when `Frontend/node_modules` is missing, or older than
`package.json` or `package-lock.json` - a pull that brought a new dependency)
and `npm run build`
(only when something changed under `Frontend/src`, or under
`libs/WWCP_Node/Frontend/src`, which holds what the web interface of every
kind of node shares and is bundled in as `@node/...`), then embeds every file of
`Frontend/dist` as a manifest resource named
`cloud.charging.open.ChargingStation.HTTPRoot.<dir>.<file>`.

* `dotnet build -p:SkipFrontendBuild=true` - backend only, reusing the
  existing `dist/`. Where there is none to reuse, the station is built without
  a web interface: a warning rather than an error, and a station that answers
  on its JSON API, serves a browser nothing, and says so at every start.
* Directory names below `dist/` must not contain a dot: the server maps the
  URL path `assets/main.1234.js` onto the resource name
  `<prefix>assets.main.1234.js`, and a dot in a directory name would make that
  ambiguous.

While working on the frontend, skip the round trip through MSBuild:

```
npm --prefix libs/ChargingStation/ChargingStation/Frontend run watch
dotnet run --project ChargingStationCLI -- --frontend libs/ChargingStation/ChargingStation/Frontend/dist
```

`--frontend` serves the files from disk, so a reload in the browser shows what
webpack has just written.


## The tests

```
dotnet test libs/ChargingStation/ChargingStationTests
```

They start real stations and talk to them over HTTP the way the browser does.
What the node below does on its own - the file's sections, the log, the clock
and the time servers, name resolution, the certificate store, the accounts'
roles and the ports - is tested in WWCP_Node's own `WWCP_Node_Tests`, against
a node of no particular kind, and so are the two helpers these tests take
their ports from: `TestPorts`, which hands no port out twice in a test run and
starts a station again on fresh ports where another test run on the machine
took one before the station could bind it, and `ClosedPort`. And what every
node has to answer over HTTP alike is WWCP_Node's conformance suite,
`NodeConformanceTests` in `WWCP_Node_TestKit`, which
`ChargingStationConformance` runs against a station - see
[WWCP_Node's README](https://github.com/OpenChargingCloud/WWCP_Node#testing-a-kind-of-node).

| | |
|---|---|
| `ChargingStationConformance` | what every node has to answer, asked of a station: the sign-in, the configuration, name resolution and the time servers, the log and its stream, stopping with browsers watching, the certificate store and the web interface |
| `WebInterfaceTests`     | the display's own page out of the same bundle as the web interface, and that it is not the web interface |
| `AuthenticationTests`   | what the station's roles may do, and what the display's port must never serve |
| `ConfigurationAPITests` | the station's own sections, and both OCPP nodes |
| `FileLogTests`          | a station's log on disk: its files called what they always were, with the first line of a run in them |
| `FinalAnswersTests`     | a back end whose answer meant no - 401, 400 - dialled again after a while: five minutes at first, twice as long after every such answer in a row, an hour at most, said with when on the page, at once when the connection is changed or only saved as it is, and connected once the back end lets the station in |
| `ShutdownTests`         | a station that is told to stop stops - without a display, or with an app on the WebSocket |
| `OCPPNodeTimersTests`   | a station that is let go of stops its OCPP nodes, and those a change of its EVSEs replaced: none of their timers ticks on; and both nodes resolve names with the station's DNS client rather than one of their own, whose cache's timer nothing stopped |
| `LocalAppTests`         | an app starting and stopping a charge with a card's UID, over HTTP and over the WebSocket, the same way through both, racing a card and a payment for an outlet - and nothing else on its port |
| `PortTests`             | what a station says when one of its ports is taken, that it lets go of the others, and that the ports a test gives it are given to nobody else in the run |
| `AccessMatrixTests`     | every guarded route of the API asked by each of the five roles: let in where it was, and nowhere else |
| `SignerRolesTests`      | a request a CSMS sends, signed, held to the role of its key as the page holds an account to it: the support restarts an idle station, lets go of a cable and has the EVSE status reported again, and nothing more; the operator restarts at once and updates the firmware, until a calibration certificate makes the station metrologically relevant and the firmware the installer's; a pin set left to its signers; and nothing asked while the policy is off |
| `SignerRoleProvisioningTests` | which keys sign as which role, written by signed role assignments and kept beside the configuration: the first owner made at the station, a role given its keys by an assignment the owner signed, the mode of the policy - all of it there after the station is made anew, and no version taken again; over OCPP, an `AddSignerRole` the owner signed gives the support its key, the CSMS is told with `RoleTableChanged`, and `MessageSignatureController` and `SignerRoleController` are read and written by who may; the keys `signatures.*` of OCPP 1.6 |
| `SignerRolesAtTheStationTests` | the signer roles at the station itself: the JSON API of the page and `signerroles` at the command line write through what the OCPP messages write through - the first owner from its public key, an assignment a stranger signed refused, a version taken once, the last owner not removed, a policy table that is the one of both OCPP nodes, and the reset that is asked twice |
| `RolesFromTheFileTests` | roles the configuration file adds, where only a station can say it: kept out of the station's own routes, and named in a refusal among the station's roles |
| `CertificateStoreTests` | the certificate store over the wire: the kinds it keeps and the ones it does not, what each of them is for, that only the administrators change it, and what a start says about the keys in it |
| `StationHTTPSTests`     | the switches of the `web` section as ChargingStationCLI hands them on: `--https` with an identity imported at the same start, shown with HSTS and a secure session cookie, and behind a `--trusted-proxy` the sign-in's ration of guesses counted per client |
| `ConnectionStateTests`  | where each connection stands, as the Connections page is told: connected, lost and when it is tried next, not reached, turned away on its way back |
| `TalkingToTheCSMSTests` | a CSMS the station connected to is answered over that connection and told the station's security events - at once, and what waited as soon as it is reached - in OCPP 1.6 and 2.1; after a change of the EVSEs the station hangs up and connects again through its new nodes, and a station stopped afterwards hangs up; and registering: the BootNotification once connected, nothing else and no heartbeat until it is accepted, asked again after the interval a Pending or a Rejected gives, heartbeats at the interval an Accepted gives, again after a change of the EVSEs or of the nameplate, not when an accepted connection comes back, and the OCPP 2.1 node's queue tried again by the clock |
| `SshConnectionStoreTests` | ssh:// connections as they are written down: a host key pinned or not, refused where it is no key or beside a WebSocket, no certificate and no TOTP password over SSH, the first host key written down only where nothing changed, and kept by a save of a page drawn before it |
| `ConnectingOverCBORTests` | a connection saying how its OCPP messages are written: `ocpp2.1, ocpp2.0.1` offered where it says nothing or "json", `ocpp2.1cbor` alone for "cbor", `ocpp2.1cbor` first for "auto", which falls back to JSON where the back end has no CBOR; a BootNotification in binary frames and none in text ones; a back end that took a "cbor" connection without the subprotocol let go of and tried again only after a long while; what is no encoding refused, for OCPP 2.1 and OCPP 1.6 alike; a change keeping what it does not say; the connection test asking its Heartbeat in CBOR, and failing where a "cbor" connection came to none |
| `AgainstACSMSNodeOverCBORTests` | the station program against a CSMS node of WWCP_OCPP, over `ocpp2.1` and over `ocpp2.1cbor` ("cbor" and "auto"): registered, its BootNotification read by the class of the message, asked by the CSMS for a Heartbeat and sending it; nothing told of as a message of the binary format |
| `AgainstACentralSystemNodeOverCBORTests` | the station program against a central system node of WWCP_OCPP in OCPP 1.6, over `ocpp1.6` and over `ocpp1.6cbor` ("cbor" and "auto"): registered, its BootNotification read by the class of the message, asked by the central system for its configuration and answering; nothing told of as a message of the binary format |
| `SignatureFormatsOfAConnectionTests` | a connection saying which signatures the messages the station signs for it get: "jws", "cose", "both" told the OCPP node when the connection is made, nothing and "policy" left to the signature policy; a change told the node as well; what names no signatures refused, for OCPP 2.1 and OCPP 1.6 alike; a change keeping what it does not say, and "policy" taking it back |
| `ConnectingOverSSHWithCBORTests` | an ssh:// connection agreeing on the subprotocols a WebSocket agrees on: JSON where it says nothing, `ocpp2.1cbor` and a BootNotification in the binary messages of the subsystem for "cbor" and "auto", JSON for "auto" where the server has no CBOR; a server without CBOR not spoken to by a "cbor" connection; the connection test over SSH asking its Heartbeat the way the connection speaks; what the connection agreed on said by the station as of a WebSocket; which signatures it writes told the OCPP node, and taken back by "policy" |
| `ConnectingOverSSHTests`  | a station connecting to its CSMS over SSH: signed in as the URL says with a key of its own, registered, the host key it was shown written down; a server showing another host key than the one pinned not believed and not signed in to, a login not taken tried again only after a long while - nor sooner one turned away once a CSMS that was down at the start is up - and a test that says which host key it saw and writes nothing; a host name only the station's name servers know reached, and a WebSocket's test that stops where they know nothing |
| `StationCLITests`       | the station's command line: the one a session over SSH gets is made by the station itself, has every node's commands and the station's own, and is the one on the console |
| `EVSEsCommandTests`     | `evses` at the command line: each EVSE by what is written on it, available, charging at what power - the display's ramp, said to be simulated, where no meter is read; what a meter measures is in `MeterTests` - since when, how and for whom, out of service, and out of service once a session ends; and asked over SSH by the support, who sees what is going on and nothing else |
| `ConnectionTestRequestTests` | what a connection test asks in OCPP: a Heartbeat as it was sent, its answer and how long it took, and how far the back end's clock is off; an error as an answer; no answer, or one to something else, failing the test; `none` asking nothing; and `testconnection` at the command line, by description and by identification, line by line with its milliseconds |
| `NameplateTests`        | what the station tells a CSMS it is - vendor, model, serial number, firmware - read and changed from the web interface, held to what OCPP 1.6 takes, the OCPP nodes built anew with it; and, in `NameplateFromTheFileTests`, said from the start where the file says it |
| `CommissioningOverSSHTests` | a tool speaking OCPP 2.1 to the station over its SSH server: answered under its account's name; a tool that offers `ocpp2.1cbor` answered in CBOR, and one that offers `ocpp1.6cbor` by the OCPP 1.6 node; the CSMS on the uplink still sent what the station has to say, and answered, while a tool is connected; only an account that may run `commissioning` let in; off where the file says nothing, switched on and off at once and written down, a tool let go of when it is switched off; no HELLO naming another node, no account named like the CSMS or the station; a node built anew served as well; and the section's one switch |

Two of them are about the station having more than one door. The display is a
second single-page application on a second server, with no sign-in at all - so
its port has to serve its own page and none of the administration. It is worth
asserting rather than assuming: the session cookie really does reach that
port, because cookies belong to a host and not to a port. What keeps the two
apart is that they are two servers with two sets of resources. The local app
server is a third, and `LocalAppTests` asserts the same of it: a start and a
stop, and nothing that says what the station is.

`ShutdownTests` is the one with a history. An event stream is a request that
has been answered and is still being written to, and it waits for the next log
entry rather than for its socket, so the server closing that socket underneath
it does not end it; a station with one browser on the Logs page used to take a
kill timeout to shut down instead of stopping. `Stop()` ends the streams
first, and these say it still does.

`OCPPNodeTimersTests` has one as well. An OCPP node's maintenance ticks every
second, and each tick holds a thread of the thread pool while it waits for a
lock every node of the process shares. A station used to leave its two nodes
ticking when it was let go of, so a test run that makes a station for nearly
every test had hundreds of them ticking by the time it reached the meters,
and on GitHub's Windows runners, with four cores, the thread pool ran dry and
the run hung - in a different test each time. A station now stops its nodes
when it is let go of, and these say it does.

So does `TalkingToTheCSMSTests`. The station made its connections without
telling its OCPP nodes that the CSMS was at the other end, so it answered none
of the CSMS's requests, and its security events and the events of its monitors
never left the queue. Every test that connected asked only whether the
connection was made; these ask what goes over it. They also ask whether it
registers as OCPP has it: the station sent no BootNotification and no
heartbeat at all, and its OCPP 2.1 node tried nothing again by the clock.

Each test builds its own station, on ports the operating system has just
confirmed are free and with its own directory for what a station writes: its
accounts and its configuration file. Nothing reaches the network: the
configuration written before each station switches the time client off, which
is what stops the clock check from being scheduled at all, and the station
that starts with the default four is never started. A test that asks a time
server something has it refused before anything goes out: the time client
switched off, a name that is none, or name resolution switched off. And a station is built with `V2GOptions.Off` unless it
is handed something else.


## What is where

| | |
|---|---|
| `ChargingStation.cs`      | the station: a `WWCPNode` with its own sections of the file, the JSON API, the display and the OCPP nodes on top |
| `HTTPAPI/CSHTTPAPI.cs`    | what the station adds to the JSON API every node answers at `/api` - its EVSEs, connections, power, reservations, sessions and messages; the rest, sign-in, status, log and the event stream among it, is WWCP_Node's `NodeHTTPAPI` |
| `HTTPAPI/LocalAppHTTPAPI.cs` | the local app server: `POST /localStart`, `POST /localStop/{SessionId}` and the WebSocket `/localApp`, one piece of code behind both doors |
| `ChargingStation.LocalApp.cs` | what those do: a card's UID held up by an app, and the handle it is given to stop what it started |
| `ChargingStation.Display.cs` | the display's own server: built, and moved to another port while the station runs, the old port saying where it went for a while |
| `ChargingStation.Logos.cs`, `Kiosk/Logos.cs` | the logos the display shows as files put up over SFTP: the two areas in `logos/`, what a logo file may be, and the URL the display fetches it by |
| `ChargingStation.Tariffs.cs` | the default tariff a CSMS gives each EVSE with `SetDefaultTariff` (over OCPP 1.6 as a message of its own, by connector id), kept while the station runs, taken away by `ClearTariffs` and told by `GetTariffs`, and its price on the display: gross, per kWh first, the first price whose conditions hold now, whether another may come to apply during the charge, and the least and the most a charge costs |
| `Web/StationAccess.cs`    | the resources a station adds to the node's, and its three roles as data - `cpo`, `installer` and its own `support`, beside the node's `viewer` and `systemadmin` |
| `ChargingStation.SignerRoles.cs` | what the signer of a request a CSMS sends may have done: the role of its key, held to this station's roles, and whether the station is metrologically relevant |
| `ChargingStation.Signatures.cs` | which keys sign as which role and how signed messages are held to the policy: the station's table of signer roles, the policy table it was given and the settings of the policy, kept in `signatures/signer-roles.json` and given to both OCPP nodes; `MessageSignatureController`, `SignerRoleController` and the keys `signatures.*` of OCPP 1.6 |
| `CommandLine/SignerRolesCommand.cs` | `signerroles`: the roles and their keys, a role assignment or the first owner from a file, the mode of the policy, and the reset |
| `ChargingStation.Certificates.cs` | the kinds of certificate this station keeps in the node's store, and the store as the Certificates page reads it |
| `Connections/` of `WWCP_OCPP_Node` | the back ends this station connects to, and the keys and certificates it holds up when it gets there: no code of the station's own any more, but that of every node that connects to a CSMS |
| `ChargingStation.Configuration.cs` | what the Configuration pages read and write: one resource per thing, each saying which fields may be changed |
| `EVSEs/`                  | the EVSEs this station has, and the file they live in |
| `ISO15118/V2GLink.cs`     | the wire below the charging cable: SLAC, SDP and the V2G endpoint, and every event of theirs in the log |
| `Frontend/`               | the npm project: `src/pages/` are the station's own pages, and `src/main.ts` says what its menu has and who may see each entry, and what the certificate store says in the station's words; the menu around them, the sign-in, the Logs page and the pages of the name servers, the time servers and the certificate store are WWCP_Node's |

The log, the configuration file, name resolution and the time are the node's,
and so are their pages' JSON: `WWCPNode.cs`, `WWCPNode.Clock.cs`,
`WWCPNode.Diagnostics.cs`, `Logging/` and `Configuration/` in WWCP_Node. What
this repository adds to them is what a charging station is: its own sections
of the same file, read from the document the node has already read; its
resources and its roles, which the node puts together with its own and the
file's, makes a group of at every start and answers for; the
display's port and the local app server's, taken in `OnListening` before the
station calls itself started; the kinds of certificate it keeps in the node's store -
TLS's four, and the three roots Plug & Charge checks a vehicle against; and its
own cards on the Configuration page.

Serving the bundle is Hermod's: `MapSinglePageApplication` with an
`EmbeddedContentSource` or a `FileSystemContentSource` does the entity tags,
the conditional requests, the Brotli and gzip negotiation, the caching policy
and the security headers, and answers a URL that names no file with the stub.
This project brings the bundle and one literal route for `/favicon.ico`, which
browsers ask for whatever the page says and which the bundle carries as an SVG.


## The wire below the charging cable

Off unless `--v2g` asks for it: binding UDP 15118, joining an IPv6 multicast
group and putting a listener on a link-local address is not something to do on
a developer's laptop because the binary happened to start.

Three things, in the order a vehicle meets them:

1. **SLAC** matches the powerline modem in the car to the one in this station,
   so that the two share a network and nobody talks to the car parked next to
   it (ISO 15118-3, HomePlug Green PHY). The real medium is AF_PACKET and
   therefore Linux; `--slac-udp 127.0.0.1:0` runs a simulated one on a bench.
   The simulated medium is never chosen by itself - a station that matched
   vehicles over UDP without being told to would look like it works and be
   talking to nothing.
2. **SDP** answers the car asking, over IPv6 multicast, where the V2G endpoint
   is.
3. The **V2G endpoint** is what that answer points at: a TCP listener, with
   TLS 1.3 where `--v2g-cert` gave it a certificate.

And, below a **megawatt** coupler, a fourth thing instead of SLAC: a 10BASE-T1S
bus that this station coordinates. MCS has no powerline and nothing to sound;
its link is a multidrop twisted pair with up to eight nodes on it, and the nodes
are not only the vehicle - a temperature sensor in each pin of the coupler is a
node too, asked every cycle whether the pin is getting hot. The `v2g` section of
the configuration file carries it, beside everything else below the cable:

| | |
|---|---|
| `t1sTransport` | `none`, `auto`, `afpacket` or `udp`. `none` is how a bus is taken away, and `auto` takes a real adapter where there is one and nothing anywhere else |
| `t1sBus` | the multicast group and port of the emulated medium. Naming one and no transport means `udp`, because a group is a thing only that medium has |
| `t1sInterface` | the adapter, for AF_PACKET - the V2G interface when this says nothing; the interface to join the group on, for UDP |
| `t1sName` | what this station calls itself as the coordinator |
| `t1sCycleMs` | the pause between cycles, which is how often every node is asked |
| `t1sWarningC`, `t1sOverloadC` | where the thermal lines are drawn. Given together, never alone: they make sense only against each other |

The **V2G** page shows the bus while it runs - who joined, what each pin reads,
and what this station makes of it - and a pin past its limit is a critical line
in the log and a `ThermalStateChanged` event on the link. The emulation and what
in it is the standard is in
[`WWCP_ISO15118_T1S`](https://github.com/OpenChargingCloud/WWCP_ISO15118).

They are wired to each other and not merely started next to each other: the
listener is bound first, and the port the operating system gave it is what SDP
advertises. Likewise, a station without a certificate advertises `NoTLS`
rather than sending every vehicle into a handshake that cannot finish - and
says so, loudly, at startup.

```
18:14:58,892 NOTICE  15118 v2g tls  The V2G endpoint is listening on [::]:53256 without TLS.
18:14:58,901 NOTICE  15118 sdp      SDP is answering on 'eth1', pointing vehicles at port 53256.
18:14:58,907 NOTICE  15118 slac     SLAC is listening on the powerline interface.
18:15:17,596 NOTICE  15118 v2g      A vehicle connected to the V2G endpoint.
```

From there the session runs to its end: SupportedAppProtocol settles which
standard and which mode - ISO 15118-20 is offered before -2, in the mode of the
outlet behind the socket, and a megawatt coupler offers no -2 -, and the state
machine of the ISO 15118 library for that pair drives the rest, the charging
loop, a pause and a renegotiation included. A paused session is kept for the
vehicle that comes back and can prove it is the one that paused.

What is **not** there yet:

- **Contract certificates are not checked.** A Plug and Charge contract is
  read, reported and believed, and the log says so.
- **The session is no OCPP transaction.** What a vehicle agrees on the cable
  and what the station tells its CSMS of a session are two things that do not
  know of each other yet.


## Configuration

Everything this station can be told in writing lives in one file,
`configuration.json` (`--config <file>`), with one section per subject:

```json
{
  "dns":   { "enabled": true, "servers": [ { "address": "9.9.9.9" } ], "useCache": true },
  "nts":   { "groups": { "legal": { "enabled": true,
                                     "servers": [ "ptbtime1.ptb.de", "ptbtime2.ptb.de",
                                                  "ptbtime3.ptb.de", "ptbtime4.ptb.de" ],
                                     "minServers": 2 } } },
  "power": { "uplinkPowerLimit_kW": 55 },
  "evses": [ { "id": 1, "maxPower_kW": 22,
               "connectors": [ { "id": 1, "type": "sType2", "maxPower_kW": 22 } ] } ],
  "availability": { "operative": true },
  "calibration": [ { "id": "meter-evse-1", "pem": "-----BEGIN CERTIFICATE-----\n..." } ],
  "rfid":  [ { "id": "reader-a", "kind": "PC/SC", "evse": 1, "enabled": true } ],
  "operator": { "name": "Stadtwerke Musterstadt",
                "emps": [ { "id": "emp-one", "name": "Elektro Mobil GmbH", "tokenPrefixes": [ "04A2" ] } ] },
  "webPayments": { "enabled": true, "urlTemplate": "https://pay.example.org/{evseId}/{TOTP}",
                   "sharedSecret": "..." },
  "nameplate": { "vendor": "GraphDefined", "model": "ChargingStationCLI", "serialNumber": "CS-0001" },
  "commissioning": { "enabled": true },
  "meterValues": { "interval": 60, "measurands": [ "Energy.Active.Import.Register", "Power.Active.Import" ] }
}
```

`meterValues` says what the back end of a transaction is told of the meter
while the transaction runs: every `interval` seconds - 0, the default, for
never - the `measurands` listed, of what the meter of its EVSE was last read
to measure (`Energy.Active.Import.Register` by default, totals only). Over
OCPP 1.6 that is a MeterValues with the transaction's id, over OCPP 2.1 a
TransactionEvent `Updated` with `MeterValuePeriodic`. It is one setting
however it is said: `MeterValueSampleInterval` and `MeterValuesSampledData`
of OCPP 1.6, `SampledDataCtrlr`'s `TxUpdatedInterval` and
`TxUpdatedMeasurands` of OCPP 2.1, the Meters page, `metervalues` at the
console and `/api/v1/configuration/meterValues` - each written back into
this file, and each changed by who may edit `meters`.

Its `publicKey` says whether the signed value of a session carries the public
key of the meter: `PublicKeyWithSignedMeterValue` of the OCA paper "Signed
Meter Values in OCPP" (v1.0, 2025-02-10) - `Never`, `OncePerTransaction` (the
default) or `EveryMeterValue`, the latter two the same here, as the one signed
value goes with the end. It is one setting too: the configuration key of OCPP
1.6, `OCPPCommCtrlr`'s variable of OCPP 2.1, the Meters page and
`/api/v1/configuration/meterValues`. The key goes as `oca:base16:asn1:<hex>`
in base64 in both versions, and so does the OCMF document as
`signedMeterData`, with `encodingMethod` `OCMF`; over OCPP 1.6 the signed
value is the `SignedMeterValueType` of OCPP 2.x as JSON. The key of the meter of each EVSE is the read-only
`MeterPublicKey1`, `2`, ... of OCPP 1.6 and `FiscalMetering`'s `PublicKey` at
the EVSE of OCPP 2.1 - the one its last signed session was signed with, empty
while it signed none.

One file rather than one per subject, because these are read together, changed
together and backed up together - and because "what is this station configured
as" should have one answer that fits on a screen instead of a directory to go
through.

The node below reads the sections every one of these programs has - `dns`,
`nts`, `certificates`, `roles`, `ssh` and `web` - and the station reads its own
from the same document; each passes over what is the other's. The node's
certificate store is `certificates/` beside this file (see
[Certificates](#certificates)) - the keys the station connects to its back ends with
are in it, as TLS identities, and the ones still waiting for their certificate
below `certificates/requests/` -, the connections in
`ocpp-connections/` - and the key it signs in with over SSH in
`ocpp-connections/ssh/` - and what it offers a vehicle comes with its V2G
options.

`web` says how the web interface, the JSON API and the sign-in are reached
safely. With `--any` they are on the network, and without `web` the password,
every API key and the session cookie cross it in the clear. Either HTTPS of
the station's own, with certbot's PEM files, read again when they change,

```json
"web": { "tls": { "certificate": { "fullchain": "/etc/letsencrypt/live/cs.example.org/fullchain.pem",
                                   "privateKey": "/etc/letsencrypt/live/cs.example.org/privkey.pem" },
                  "redirectPort": 80 } }
```

or with `"certificate": "store"` and the store's `tlsServerIdentity`, put there with
`--import-certificate tlsServerIdentity=<file>` or on the **Server identities**
page; with HSTS, and optionally a port of plain HTTP that only redirects. Or
the reverse proxy in front that does the HTTPS:

```json
"web": { "trustedProxies": [ "127.0.0.1", "::1" ] }
```

Then the client the proxy names in `Forwarded` or `X-Forwarded-For` is who the
log, the sign-in's ration of guesses and an API key bound to addresses see, and
the session cookie is a secure one where the proxy says its leg was HTTPS. The
switches `--https`, `--https-cert <file>` with `--https-key <file>`,
`--redirect-port <number>` and `--trusted-proxy <address>` say the same and win
over the file. Neither said and listening beyond the loopback, the station
warns in its log, below its banner, on the Configuration page and above every
page to its administrators. WWCP_Node's README has all of it;
`StationHTTPSTests` holds the station to it.

**What is missing is not what is empty.** A section the file does not mention
leaves whatever the station was handed at construction; a station handed
nothing falls back to the system default. So the order is: system default, then
what the constructor was given, then what the file says - each only where it
actually speaks. That is what makes a three-line file a legitimate thing to
have: somebody who only cares about the name servers should not have to write
down the retry count to say so.

A section this station does not know is passed over and **kept**: a file
written by a newer station starts an older one, and saving from the web
interface will not delete the part it did not understand.

### The pages

| | |
|---|---|
| `/configuration`             | what the station is made of, read-only |
| `/configuration/dns`         | name resolution: on/off, the servers, the settings, and a test |
| `/configuration/nts`         | the groups of time servers, a tab each and a "+" tab for another: on/off, the servers and what they are held to, a test of each, and "Sync now" |
| `/configuration/power`       | what the grid connection allows, against what the EVSEs could draw |
| `/configuration/evses`       | the EVSEs: add, remove, renumber, the cables and their limits |
| `/configuration/rfid`        | the card readers: which ones, where they sit, and on or off |
| `/configuration/calibration` | the calibration certificates this station runs under |
| `/configuration/nameplate`   | what the station tells a CSMS it is, and whether each OCPP node is accepted |
| `/configuration/commissioning` | a tool speaking OCPP to the station over its SSH server: on or off, where it connects, who is connected |
| `/configuration/ocpp-server` | the station port a CSMS or a local controller connects to, where the station cannot connect to them - the routes every node that serves OCPP has, with its WebSocket logins (`/logins`) and the chains it accepts (`/trust`) |
| `/configuration/connections` | where the station connects to - and who connects to it, where **The other end connects** is ticked -, what it proves itself with, and where each connection stands - on its tab **New connection** one is written down, and on its tab **Credentials** the logins and TOTP secrets it proves itself with (`/configuration/authentication` leads there) |
| `/configuration/client-identities` | **Client identities**: who the station is - to a meter, and to a back end it connects to: TLS identities brought with their key, or whose key is made here (tab **New key**: a signing request - to a template, with the key usages asked for - and, below it, a new SSH key). A key still waiting for its certificate stands among them, with its request to copy or to send to the CSMS |
| `/configuration/certificates` | the certificate store: the roots it believes, what it presents, and the servers it recognises |

    GET  /api/v1/configuration/dns          PUT with the fields to change
    POST /api/v1/configuration/dns/query    {"name": "...", "recordTypes": ["A"]}
    GET  /api/v1/configuration/nts          the legal group: PUT with the fields to change
    POST /api/v1/configuration/nts/sync     NTS-KE + one authenticated NTP request
    GET  /api/v1/configuration/nts/groups   every group; POST {"id": "local"} makes one, switched off
    GET  /api/v1/configuration/nts/groups/{id}   PUT, DELETE (switched off only), POST .../sync and .../test
    GET  /api/v1/configuration/power        PUT with {"uplinkPowerLimit_kW": 55}, null clears it
    GET  /api/v1/configuration/evses        PUT with {"evses": [...]}, all of them at once
    GET  /api/v1/configuration/rfid         PUT with {"readers": [...]}, all of them at once
    GET  /api/v1/reservations               POST {"idToken": "...", "evse": 1, "minutes": 15}
    POST /api/v1/reservations/cancel        {"reservationId": "..."}
    GET  /api/v1/messages                   POST {"text": "...", "priority": "...", "state": "...", "evse": 1}
    POST /api/v1/messages/clear             {"id": "..."}
    GET  /api/v1/configuration/calibration  PUT with {"certificates": [...]}, all of them at once
    GET  /api/v1/status/connections         where each connection this station made stands
    GET  /api/v1/certificates               POST {"kind", "content", "password", "label", "usages"}
    GET  /api/v1/certificates/{id}          PATCH {"active", "label", "usages"}, DELETE
    POST /api/v1/certificates/reload        read the store's directory again
    POST /api/v1/certificates/requests      {"subject", "algorithm", "template", "role", "keyUsages", "extendedKeyUsages", "usages", "label"}: a new key and its signing request
    POST /api/v1/certificates/requests/answer        {"pem"}: the certificate that came back, matched to the key it answers
    POST /api/v1/certificates/requests/{id}/sign     send the request of a key that waits to the CSMS, in SignCertificate
    DELETE /api/v1/certificates/requests/{id}        take a key that waits away

Every change takes effect at once - no restart, and no page that says a restart
is owed. The one exception is the connections: they are written at once and
connected when the station starts, and their page says so beside each one - see
[Connections](#connections). The file is written first and the change applied
second, because a change that was applied but not written down disappears at
the next start without anybody noticing, and that is the worse of the two
failures.

A PUT changes only the fields it names. A form with six checkboxes on it sends
six checkboxes, and a save that replaced the whole section would take the name
servers with it because the form had nothing to say about them.

A time server, and a name server asked over TLS or HTTPS, can be held to a
certificate or a root, and the NTS and the DNS page are where that is said: a
server's dialog takes SHA-256 fingerprints one to a line, adds the one the
server showed last or one the certificate store keeps for it with a click, and
says what a mismatch comes to and whether the server is held to what it is
first believed with. Its row says what was
made of its certificate the last time - believed, used although it did not
match, or refused, and why - what it is held to, and when it showed another
certificate than before. A lookup on the DNS page says the same of every
certificate it met. A server is vouched for by the roots of the machine the
station runs on and by the TLS roots of its certificate store that are kept for
it - see [Certificates](#certificates).

The time servers and the name servers are each one such field, sent whole at
every save, so every server goes with what it is held to, and the pages'
`ntsServers.ts`, `dnsServers.ts` and `pins.ts` are where that is decided and
tested, the same as the vehicle's. A list sent without the pins of the servers
nobody touched lets go of them, the ones learned on first use included - which
the NTS page did until it sent them back. What a dialog shows is what is saved,
for a server given another name as well: its pins are in front of whoever
renames it. A name server switched to a transport that shows no certificate
lets go of its pins when it is saved - the station would refuse them, and the
whole list with them - and its row says so first.

What a server learns on first use is written into its entry at the first key
exchange or handshake after a save, mostly with the NTS or DNS page still open,
which then does not show it. So the pages send every server back with what they
showed it held to as well, under `pinsAsShown`: the node changes only what was
changed on the page, so that their next save keeps what was learned in between,
and still takes away a pin that was shown and removed there.

### Who may change what

Every account carries roles, and a role is a user group of that name in the
HTTPExt API - so putting somebody in the `cpo` group is what makes them one.
Membership is asked on every request rather than remembered at sign-in: a role
taken away takes effect on the next request, not at the next sign-in.

A role is a list of permissions, each an operation on a resource and written
`dns:edit` - the same on every node, so that a role means here what it means
on a vehicle. The operations are three: `read`, `edit` for what stays changed,
and `run` for what is done now - a test, a message on the screen, a session.
The resources are the node's - `configuration`, `dns`, `nts`, `certificates`,
`ssh`, `log`, and what every node can be asked over OCPP: `node`, `reset` (a
restart once idle), `reset-immediate`, `state` (what is going on, apart from
how it is set up), `firmware` and `signatures` - and the station's sixteen, in
`Web/StationAccess.cs`:

| | |
|---|---|
| `evses`        | read, the EVSEs; edited, what is installed - EVSEs, connectors, meters, labels |
| `rfid`         | read, the card readers; edited, which readers sit where |
| `availability` | edited, an EVSE or a card reader taken out of service and back |
| `power`        | what the grid connection and each EVSE and cable may draw and deliver |
| `calibration`  | the calibration certificates |
| `display`      | edited, when the screen is dim; run, a message put on it |
| `session`      | read, the reservations; run, an outlet held, a session paid at the screen started, one stopped |
| `connections`  | where the station connects to, with what credentials and keys, and where each connection stands; run, a test |
| `v2g`          | the wire below the charging cable |
| `meters`       | how each meter is read and what it measures; edited, where it is read and whom it is believed to be, and what is told of it while a transaction runs; run, a request that writes to it |
| `providers`    | read, the e-mobility providers and their logos; edited, a logo put up, replaced or removed over SFTP |
| `nameplate`    | read, what the station tells a CSMS it is and whether it is accepted; edited, by the system administrator alone - it says what the equipment is |
| `commissioning` | read, whether a tool may speak OCPP to the station over SSH and who does; edited, switched on or off; run, the subsystem `ocpp@open.charging.cloud` for the account |
| `unlock`       | run, a stuck cable let go of - UnlockConnector |
| `monitoring`   | read, the report of the station's monitors - GetMonitoringReport; edited, its base and level set and monitors cleared - SetMonitoringBase, SetMonitoringLevel, ClearVariableMonitoring |
| `authorization` | read, the version of the local authorization list - GetLocalListVersion; edited, the list sent and the authorization cache cleared - SendLocalList, ClearCache |

Asked of the node, which answers from the roles it put together at the start:
its own three, the station's three - whose `support` is the node's and one
thing more - and whatever the configuration file adds.

| role | may |
|---|---|
| `viewer`      | `*:read` - look at everything, and change nothing |
| `support`     | `state:read`, `state:run`, `reset:run` and `unlock:run` - sees what is going on, has it reported again, restarts the station once nothing is charging and lets go of a stuck cable, and nothing else |
| `cpo`         | `*:read`, plus `dns`, `nts` and `connections` edited and run, `v2g`, `availability`, `display` and `providers` edited, `display` and `session` run, `node`, `reset`, `reset-immediate`, `state` and `unlock` run, `firmware:edit`, `monitoring:edit` and `authorization:edit` |
| `installer`   | that, plus `power:edit`, `calibration:edit`, `meters:edit`, `meters:run`, `commissioning:edit` and `commissioning:run` |
| `systemadmin` | everything, and nothing the file can take away - the certificate store included, which nobody else may edit |

The **support** is the operator's telephone support. A restart is what a caller
at a station most often needs, so many people hold it - and that is why it may
do so little: no configuration, no log, no restart while somebody is charging,
no session started or stopped.

What is going on is therefore apart from how the station is set up. How each
EVSE stands right now - `GET /api/v1/status/evses`, the **EVSEs** page outside
Configuration, and `evses` at the command line - needs `state:read`, which
everybody who may read anything holds and the support holds too; what is fitted
there, where the station connects to and what its meters are set to stay with
`evses`, `connections` and `meters`. The support is shown the EVSEs as they
stand and nothing under Configuration, and is not sent to a page that is not
theirs.

What a running station is told to do is on the same page, at the command line,
and what a CSMS asks over OCPP - each at the same right, whichever way it is
asked:

| What | Page and API | Command line | OCPP | Needs |
|------|--------------|--------------|------|-------|
| restart once nothing is charging | **Restart once idle**, `POST /api/v1/restart` | `restart idle` | Reset `OnIdle` (2.1), `Soft` (1.6) | `reset:run` |
| restart at once, ending what is charging | **Restart now**, `POST /api/v1/restart/now` | `restart now` | Reset `Immediate` (2.1), `Hard` (1.6) | `reset-immediate:run` |
| let go of a cable that is stuck | **Unlock the cable**, `POST /api/v1/evses/unlock` | `unlock <EVSE> [<connector>]` | UnlockConnector | `unlock:run` |
| tell the back ends again how the EVSEs stand | **Report the EVSEs again**, `POST /api/v1/status/report` | `send StatusNotification` | TriggerMessage `StatusNotification` | `state:run` |
| register again, or send a heartbeat | **Register again**, **Send a heartbeat**, `POST /api/v1/ocpp/send` | `send BootNotification`, `send Heartbeat` | TriggerMessage `BootNotification`, `Heartbeat` | `node:run` |

A restart is the OCPP side of the station built anew: both nodes made again,
what they were connected to hung up and connected to again, and a BootNotification
over each. Once idle, it waits for what is charging, and no new session starts
until then - a free EVSE is out of service meanwhile; at once, it ends every
session first. A cable is let go of only where nobody is charging: OCPP 2.1
says `OngoingAuthorizedTransaction` otherwise, OCPP 1.6 `UnlockFailed`, and the
session goes on - who may let go of a cable may stop no session, so letting go
of one is not a way of stopping one. The connectors have no lock this station
could drive, so what it lets go of is written into the log.

How each EVSE stands is told every back end that accepted the station, without
being asked: all of them when it is accepted and when its connection comes
back, and each one that changed, within a second - `Available`, `Reserved`,
`Unavailable`, and `Occupied` over OCPP 2.1 or `Charging` over OCPP 1.6 where
somebody charges. A BootNotification asked for is the station registering
again, with the reason `Triggered`.

The three about the same EVSE are kept apart, because they are different kinds
of statement for different people, and that is the whole reason there are two
steps above the operator.

Taking something out of service is the **operator's**: something is wrong with
an outlet, or somebody is working on it, and the person who finds that out is
the one running the station rather than the one who installed it a year ago. It
is also the one statement here that is safe to be wrong about in the careful
direction - a station that says an outlet is unusable when it is not serves
nobody, which is a nuisance; the other way round is a driver standing in the
rain.

The **installer** works on equipment that is already there and corrects the
numbers and the papers that came with it. The grid operator says the connection
may draw 55 kW rather than the 80 kW on the order, the cable that went in is a
32 A one, and here is the certificate of the meter that was fitted.

The **system administrator** says what the equipment *is* - how many sockets
there are and what shape they have. That is a claim nothing further down can
check: saying there is a CCS socket where a type 2 socket is bolted to the wall
does not change the wall, it changes what every vehicle and every back end is
told about it. The network settings are reversible and they complain; a wrong
connector does neither.

`PUT /configuration/evses` therefore needs **whichever** of `availability:edit`,
`power:edit` and `evses:edit` the request turns out to call for, because the
request cannot say: the whole list is sent either way, and taking an EVSE out of
service, correcting a cable's limit and inventing a socket are the same
document. So nothing beyond `evses:read` gets in at the door, the station
compares what it was sent with what it has, and the answer decides - under the
same lock that then applies the change, so nothing moves between the question
and the answer. One save can be more than one kind of change at once, and then
all of them are needed. The card readers are the same with `availability:edit`
and `rfid:edit`. An installer who changes a plug type gets

    403  This changes the equipment of this station. This needs the
         systemadmin role.

and the page says the same thing before the button is pressed, by making the
same comparison in the browser. A refusal names every role that could do all of
it, the ones the file adds included.

The configuration file may add roles, or say differently what one of them may
do - but not what `systemadmin` may do:

```json
"roles": { "helpdesk": [ "dns:read", "nts:read" ] }
```

A role of the file named `support` - or `cpo`, or `installer` - says
differently what the station's role of that name may do.

A role there that names a resource this station does not have stops the start,
because a typo in `dns` would otherwise be a role that quietly grants nothing,
and what the file added or changed is said in the log at every start, tagged
`security`. A group whose name is no role grants **nothing**, rather than
something, and is never taken for one because it looks similar.

The browser is told its own permissions, spelled out resource by resource, so a
page can grey out what it may not do. That is a copy of what the station
enforces, not the enforcement: every request is checked again on arrival, so
editing the list in a browser buys a button that answers 403.

### What a signer may have done

A request a CSMS sends may be signed, and a signature names a key the station's
OCPP 2.1 node knows by a role - one of the roles above. What that role may do is
what it may do on the page and over SSH: a key of the support restarts an idle
station, lets go of a cable and has the EVSE status reported again, and a request
it signed to restart at once is refused. What each action needs is the table
WWCP_OCPP ships for every charging station (white paper "Signed OCPP Messages
and Signer Roles", section 5.3); the station adds that it is **metrologically
relevant** when it runs under a calibration certificate or a meter it reads signs
its sessions - and then a firmware update needs `calibration:edit` too, which is
the installer's. That is the station's to say, never the request's, and both are
the installer's to change.

A pin set is signed by a key of the CSMS that holds no role: it is left to the
pin set signers of its connection, which the station holds it to itself.

Nothing of it is asked while the policy is off, which it is unless somebody sets
another mode.

### DNS

An entry of `dns.servers` is an address or a host name, as a string or as the
object the example above uses - which may say more, and is the form the DNS
page writes the list back in:

```json
{ "address": "9.9.9.9", "port": 853, "transport": "TLS", "queryTimeoutSeconds": 2 }
```

Without a port, the transport's own is used. `udp://9.9.9.9:53` is how the log
and the banner name a name server, and not a form the file takes: a file saying
it is refused at the start, and the page refuses it the same way, with the
entry named.

Switching name resolution off takes the servers away from the DNS client,
which is what off means - for everything that was handed that client, not only
for the parts of this station that remember to check a flag first. A query then
fails at once and says why, instead of quietly going to whatever this machine
happens to have configured.

Changing the servers exchanges them inside the client rather than building
another one, so the HTTP server, the OCPP nodes and the time client all resolve
through the new ones without a restart. The connections pooled to servers that
are gone are closed, and the cache is emptied: the point of naming other
servers is usually that the old ones were answering wrongly, and keeping their
answers would hide exactly the change that was wanted.

The test asks this station to look a name up and shows what came back, record
by record. Every step goes into the event log, so the Logs page of anybody
watching shows it too.

### NTS

"Sync now" does the whole exchange - the key exchange over TLS, then one
authenticated NTP request - and logs each step rather than only the outcome,
because the useful answer to "why can I not reach my time server" is which step
it got to.

It does **not** step the clock of this station. That is a different thing, with
meter readings and certificates hanging off it, and not something a button does
by surprise.

Pointing the station at another server replaces the client rather than
reconfiguring it: the cookies and keys an NTS client holds were issued by the
host it was made for, and carrying them to a different one would at best fail.

### EVSEs

They are edited as a whole rather than one at a time, because they are only
valid together: OCPP numbers them from 1 upwards without gaps, so removing the
third of four is a change to two of them.

Saving rebuilds both OCPP nodes from the new list - 1.6 as connectors, 2.1 as
EVSEs - so what the page shows and what a back end would be told are never two
different things. The back ends see the station hang up and connect again. A
switch alone is told to the nodes there are, and nobody is hung up on - see
[Out of service](#out-of-service).

Each EVSE has a limit and so does each of its cables, and they are not the same
number. An EVSE serves one vehicle at a time, so its limit is what the power
stage behind all its cables can deliver; a cable's is what that cable can
carry. A DC charger with CCS on one side and CHAdeMO on the other is one EVSE
with a 300 kW cable and a 50 kW one, and giving both the EVSE's number would
tell a CHAdeMO vehicle it may draw six times what its cable is rated for. A
cable may not be configured above the EVSE feeding it. The per-cable limits
reach OCPP 1.6, where a connector *is* a cable and has a `MaxPower`; OCPP 2.1
is told the shapes but has nowhere in `EVSESpec` to put the limits.

The older spelling still reads:

```json
{ "id": 1, "connectorTypes": [ "sType2" ], "maxPower_kW": 22 }
```

Every cable is then whatever its EVSE is, which is what it meant before there
was anywhere else to put the number. The file is rewritten in the newer
spelling the next time it is saved.

Connector types are **not** a closed list. `OCPPv2_1.ConnectorType` is a set of
predefined strings rather than an enumeration, and that is the point of it: a
plug this station has never heard of is still a plug somebody can charge from,
and a station that refused to describe one would be useless at exactly the
moment a new standard arrives. So anything may be typed and is passed on as
written. What OCPP 2.1 does name itself is offered as chips - read off the
protocol stack by reflection, not copied here - and a typed type that matches
one of them is rewritten in the protocol's spelling, so that `stype2` and
`sType2` do not reach a back end as two different sockets. Anything else is
marked in the page and named once in the log, because a new plug and a typo
look alike from here and only the person who typed it can tell them apart.

### Power

`"power": { "uplinkPowerLimit_kW": 55 }` is what the connection behind the
meter allows. It belongs to the building rather than to the station: it is what
the grid operator and the fuse permit, and it stays put while EVSEs are added
and taken away in front of it.

It is entirely normal for it to be below the sum of what the EVSEs could
deliver - four 22 kW outlets on a 55 kW connection is how most stations are
built, and load management is what the difference is for. So the two are not
checked against each other and neither is called wrong; the station says in its
log what it is looking at, and the page shows them side by side.

Nothing in this station enforces the limit yet, because there is no load
management here to enforce it with. Today it is a number the station knows and
reports.

### Calibration

`"calibration"` holds the certificates this station runs under, and asks for
nothing but the PEM:

```json
{ "id": "meter-evse-1", "description": "The meter in EVSE 1", "pem": "-----BEGIN CERTIFICATE-----\n..." }
```

The subject, the issuer, the serial number and the validity are read out of the
certificate rather than typed beside it, and deliberately not written back to
the file. A copy of them could only ever start disagreeing with the certificate
it was copied from, and then there is no telling which of the two the station
means.

A certificate that has already run out is kept and said so about rather than
refused - the station that may not hold its own expired certificate is the
station that cannot show what it was running under last month. One that runs
out within 90 days is a warning in the log at every start, because a
certificate running out does not stop a station from charging: it stops what it
charged from being billable, which is noticed a month later by somebody who was
not there.


### RFID

A station has one reader for the whole housing or one per EVSE, and which of the
two it is changes what the display has to do: a reader that belongs to the
station has to ask which outlet the card is for, a reader beside an outlet does
not. So `"evse": null` is the station-wide case, there is at most one reader per
place, and the placement is configured rather than discovered.

The kinds are an open set, for the same reason connector types are: a reader
this station has no driver for is still a reader somebody bolted on, and
refusing to write it down would not make it go away. It is configured, it is
shown, it is said once in the log, and it reads nothing.

**`GraphDefined.FakeRFID` is the one kind with anything behind it**, and its
cards are typed into the display rather than held against it. That is for
testing and says so on the page, in the log at every start, and on the display.

A UID is normalised on the way in - upper case, no separators - because readers
disagree about colons and dashes and a station that passed those on as it found
them would report one card as several.

### Operator and providers

`"operator"` is whose station this is: a name and maybe a logo, and the list of
e-mobility providers whose cards the display puts a name to. Cards are
recognised by the start of their UID, which is a coarse rule and deliberately
so - it is enough to print a name on a screen and nowhere near enough to bill
anybody, which is the right way round for a thing on a wall in public. Somebody
charging ad hoc has no provider, and the name over that session is the
operator's, because that is who they are buying from.

A logo is better kept as a file on the station than as a URL the screen has
to reach over LTE, or a `data:` URI that makes the file hard to read.
ChargingStationCLI serves SFTP unless the file says `"ssh": { "sftp": false }`
(see WWCP_Node's "Files over SFTP"), and over it whoever may edit `providers` -
the CPO, the installer - puts one up:

```
/logos/operator.svg
/logos/providers/<provider id>.png
```

kept in `logos/` beside the configuration file. A file is bound to its
provider by its name, and a name that is no provider's of this station is
refused before a byte is sent, with the providers there are. A `.png`,
`.jpg`/`.jpeg`, `.webp` or `.svg`, at most 512 KiB and, but for an SVG,
2048×2048 pixels; what it holds must be what its name says - the first bytes,
the header - and an SVG may hold no script, no `<foreignObject>`, no handler of
an event and nothing it would fetch from elsewhere. A refused upload leaves
nothing behind, and one picture to a provider: `ionity.svg` put up takes
`ionity.png` away. WinSCP's way of uploading a larger file - under
`<name>.filepart`, renamed after - is put in place at the rename.

A file wins over the file's `"logo"`, which stays what is shown where there is
none. The display fetches it from its own port, without a sign-in -
`/api/kiosk/logos/providers/ionity.svg?v=<the first 8 hex digits of its
SHA-256>`, a new URL for a new picture, so that it is on the screen at the next
swipe - served with `Content-Security-Policy: default-src 'none';
style-src 'unsafe-inline'; sandbox` and `X-Content-Type-Options: nosniff`, and
a 304 for a display that has it already. Who put up or removed which logo is in
the log, tagged `sftp` and `providers`.

### Web payments

`"webPayments"` is the QR code on the display: a URL carrying a time-based
one-time password over a shared secret, so that a photograph of yesterday's
screen is worth nothing. `{evseId}` in the template is filled in per outlet and
`{TOTP}` with the password. A payment is taken with the password before the one
on the screen, the one on it and the one after it, so a code read in the last
second of its slot is still good for the whole slot after it.

What the CSMS then does with the payment it tells this station over OCPP: the
EVSE is held while somebody pays (`NotifyWebPaymentStarted`) and given free
when it comes to nothing (`NotifyWebPaymentFailed`), and the charge is started
and stopped as an AdHoc session of this station (`RequestStartTransaction`,
`RequestStopTransaction`). Over OCPP 1.6 the two notifications are
DataTransfers of the vendor `cloud.charging.open`, the connector is the EVSE,
and the charge is started and stopped with `RemoteStartTransaction` and
`RemoteStopTransaction`.

The price the payment page sells at is on the display too: the CSMS gives each
EVSE its ad hoc tariff with `SetDefaultTariff` - over OCPP 1.6 the same message
and content as a message of its own, the EVSE by its connector id, its status
info as OCPP 1.6 has it -, and the display
shows it gross - per kWh first, then per minute of charging, per minute
standing after it and once a charge, with the VAT in it, and the least and the
most a charge costs where the tariff says so (see `ChargingStation.Tariffs.cs`).
The station keeps the tariffs while it runs - a CSMS gives them again once the
station registered - and counts no costs. `ClearTariffs` takes tariffs away -
those it names, those of one EVSE, or all - and the display no longer shows
their price; `GetTariffs` says which tariffs the station keeps, and at which
EVSEs each is in force.

**This is the one section with no page and no HTTP route.** The shared secret is
the one piece of configuration in this station worth stealing, and the display
it ends up on hangs in public - so it stays in the file, and changing it is
editing the file and restarting. Everything else this station can be told still
changes while it runs - the connections are written down at once and connected at
the next start, see below.

### Connections

`/configuration/connections` is where this station connects to: an address, which of
its two OCPP nodes connects to it, what it proves itself with, and whether it
connects by itself. Beside each one it says where the connection stands, and
asks again every five seconds while the page is in view - it is where somebody
looks to find out whether the station is on its back end, and a page that was
right when it was opened is not the answer to that. The page opens on the
connections there are; one is written down on its tab **New connection**, and
shown among the others once it is.

| | |
|---|---|
| connected   | since when |
| lost        | since when, tried again by itself, and which attempt comes next and when |
| not reached | not reached since the start, and tried again by itself |
| refused     | answered with something that means no - a 401, a 404, a host key not believed, an SSH login not taken - and when it is tried again: after five minutes, twice as long after every such answer in a row, an hour at most, or at once when the connection is saved, changed or not; a peer with another endpoint goes on to it instead |
| not connected | not tried, for something it needs is missing here: the credentials it names, a certificate it can show |
| failed      | connecting to it went wrong in a way that says nothing about what comes next |

**What it proves itself with** follows where it goes, as the URL is typed.
Over `ws://` and `wss://` it is one choice: nothing, a login - one written
down already, or a new one typed into the form and written down with the
connection, on the tab **Credentials** - or, where there is a TLS handshake,
the client certificates it shows. Over `ssh://` it is the SSH keys it signs in
with, and a password where wanted: a login and password of the tab
**Credentials**, or a new one typed with the connection. The keys are offered
first and the password is sent where the server then asks for one - so a
server that takes passwords alone is signed in to as well - and never to a
server whose host key is not believed. Its login is the one the URL names,
where it names one. A connection may also say that it offers **no key** at all
(`"identities": [ {"id": "none"} ]`) and signs in with its password alone.

The password may be the **one-time password** of a TOTP secret, worked out as
it is asked for. Unbound, it is the answer to the server's prompt
(`keyboard-interactive`) or a password, whichever the server asks for - and
the card says that whoever the session ends at can read it. Where the
credentials **bind the password to its session** it is sent as the SSH
authentication method `totp@open.charging.cloud`, worked out with the session
identifier and so good in no other session, to a server that takes that method
and to no other; unbound credentials use that method too wherever the server
offers it. The white paper *SSH Authentication Extensions for OCPP* says how
it is made and checked. The token is the one of HTTP TOTP, not the six digits
of an authenticator app.

Certificates and keys are ticked, and several may be: each from a time on
(`"identities": [ {"id": ...}, {"id": ..., "from": "2027-01-31T00:00:00Z"} ]`),
which is how a key is changed at the moment its server was told and not when
somebody stands beside the station. An identity whose time has not come is not
shown. Of those whose time has come the one that came last goes first, and of
two that say no time the one ticked first: over TLS, where one certificate is
shown in a handshake, the first that can be shown is - one switched off or run
out is passed over for the one before it - and over SSH all of them are offered
to the server in that order. The time is looked at when the connection is
made; a connection that stands at that moment goes on with what it showed
until it is connected again.

**Trying a connection.** A connection that is only written down is never
tried, so the **Test** button beside it, `POST
/api/v1/configuration/connections/test` with its fields, and
`testconnection <id or description>` at the command line make it once: its own
client, nothing written down, nothing left connected. The answer is a log with
the milliseconds since the test began at every step - the name looked up, the
TCP connection, what the server showed and why it is believed, the handshake
and what it was opened over - and `ok`, `runtime_ms` and the `steps`.

A handshake says that something took the connection; whether OCPP is spoken
on it is known once it was asked. So a test asks: a **Heartbeat**
(`[2,"test-…","Heartbeat",{}]`), which is the same in OCPP 1.6 and 2.x and
changes nothing at the back end, over the WebSocket or the SSH subsystem the
test opened. The answer says what was sent, what came back and how long that
took, as steps and under `ocpp`: `request`, `sent`, `sentAt_ms`, `answered`,
`answer`, `error` and `roundTrip_ms` - and how far the back end's clock is
from the station's, where it said its time. A CALLERROR is an answer: a back
end that has not accepted a BootNotification of the station may refuse
anything else, and has then read a request and answered it in OCPP, which is
what was asked; the test gets through with a warning. No answer within ten
seconds (`ChargingStation.TestAnswerWithin`) fails the test, although the
connection could be made. `"ocppRequest": "none"` - `none` as the last word at
the command line, **and ask nothing** in the choice beside the button - asks
nothing, and is the test up to the handshake. The page says above the log what
came of the question: answered and within how many milliseconds, answered with
an error, or not answered.

**JSON or CBOR.** The OCPP messages of a connection are JSON in text frames,
as OCPP defines it, unless the connection says otherwise under `encoding`:
`"cbor"` is every message as CBOR in a binary frame, agreed on as the
subprotocol `ocpp2.1cbor` - `ocpp1.6cbor` for an OCPP 1.6 connection - and
nothing else: a back end that does not speak it is not connected to some
other way. `"auto"` offers the CBOR subprotocol first and the JSON ones after
it (`ocpp2.1cbor`, `ocpp2.1`, `ocpp2.0.1`; `ocpp1.6cbor`, `ocpp1.6`), and takes
what the back end chooses. `"json"` is what a connection that says nothing
is. It is the same over a WebSocket and over `ssh://`, which agree on the
same subprotocols. What a connection came to - over a WebSocket and over
`ssh://` - stands in the log, on the connections page (a chip "CBOR") and
under `subprotocolInUse` in what `GET /api/v1/configuration/connections`
answers. A connection test offers
what the connection would, asks its Heartbeat as CBOR where the handshake came
to it, and shows the frames it receives as the JSON they stand for.

**Which signatures.** What the station signs, it signs the way its signature
policy says - the JWS over the JSON of a message, unless the policy says
otherwise - and a connection may say otherwise for the messages that leave
over it, under `signatureFormats`: `"jws"`, `"cose"` for the COSE_Sign1 over
the CBOR of the message, or `"both"`, next to each other. `"policy"` is saying
nothing, and takes back what a connection said. A COSE signature signs the
CBOR of a message whatever the connection carries, so it does not need
`"encoding": "cbor"`; it is read by a back end that knows the message. What
the station verifies is no matter of this: every signature it can read. An
OCPP 1.6 connection says it as an OCPP 2.1 connection does.

**Which HTTP.** The WebSocket of a `ws://` or `wss://` connection is opened
over HTTP/1.1 (the Upgrade of RFC 6455), over HTTP/2 (the extended CONNECT of
RFC 8441) or over HTTP/3 (the same over QUIC, RFC 9220), and a connection says
which under `httpVersion`: `"1.1"`, `"2"` or `"3"` is that one and nothing
else - a back end that does not take it is not reached some other way - and
`"auto"`, which a connection that says nothing is, leaves it to the back end:
the station offers HTTP/2 and HTTP/1.1 (ALPN) and takes what the server
chooses, and without TLS, where there is nothing to choose with, HTTP/1.1.
HTTP/3 goes over UDP, on the port of the number of the back end's TCP port,
and needs a `wss://` address, as QUIC is TLS and nothing else. `"auto"` comes
to it by the back end's own word: a back end that says with a connection it
accepts that it is reached over HTTP/3 (`Alt-Svc: h3=":port"`, RFC 7838) is
connected to over HTTP/3 the next time, for as long as it said and no longer than
the station runs; where it is not found there, it is connected to as before. Who
the station is, what it shows for it and what its server is held to - its
roots, its pins, its key - are the same over all three; a client certificate
is shown over HTTP/3 with a key of ECDSA P-256, ECDSA P-384 or RSA. The page
and the log say which version a connection came to, and so does its test.

**A one-time password bound to its connection.** Credentials of the kind
TOTP may say `"tlsChannelBinding": true`: the password is then made with
keying material of the TLS session it is sent over (RFC 8446, section 7.5), which
the back end has too and nobody else, so a password read off one connection is
none on another. The TLS of QUIC exports that material and .NET's `SslStream`
does not, so the password is bound on a connection that says `"httpVersion": "3"`
and on no other: one that names HTTP/1.1 or HTTP/2, or leaves the choice to the
server, is not connected with such credentials and says so, where it is written
down and where it is connected or tested. The back end has to verify the password
as bound - a WebSocket server of this stack does, over HTTP/3.

**Over SSH.** `ssh://cs001@csms.example.org:2222` speaks the same OCPP over
the SSH subsystem `ocpp@open.charging.cloud`. The station signs in as the URL's
login - or the login of the HTTP Basic credentials it names, or else the name of
the OCPP node that connects - with a key of its own, an Ed25519 key made the first
time an ssh:// connection is written down, tested or connected, and kept in
`ocpp-connections/ssh/`, where only its owner may read it. The page shows its
public half, the line for the server's `authorized_keys`; credentials add their
password where the server asks for one - written into the file, or kept from
before: the page offers an ssh:// connection its keys and nothing else.

That is the station's own key, which every ssh:// connection that names none
signs in with and which its back end changes over OCPP. Further keys are made
on **Client identities**, under "SSH keys" (`POST /api/v1/configuration/sshKeys`
with `{"label"}`, `.../sshKeys/remove` with `{"id"}`, both at
`certificates:run`): a key for one server and not the next, or the key that
follows another. They are kept in `ocpp-connections/ssh/keys/`, and a
connection ticks the ones it signs in with. A key a connection still names is
not removed, and the station's own never is. A TLS client certificate and a TOTP
password are refused over SSH: there is no TLS handshake to show the one in,
and no HTTP to answer the other in.

The server is believed by its host key: the fingerprint (`SHA256:...`) or the
public-key line written beside the connection. Left empty, the first server
that answers is believed and the key it showed is written in - from then on it
is the only one taken. A save of the page leaves a key written down that way
alone, unless the field was typed into. A server that shows another key is not
believed, nothing is signed in, and it is tried again only after a long
while; so is one that does not let the station in - also while the station is
still trying to reach it for the first time. The connection test says which host key it was shown
and writes nothing down.

What the server needs for it - the station's public key given with
`stationKeys`, a group that takes SSH keys - and the whole way step by step is in
[Charging stations over SSH: a walk-through](https://github.com/OpenChargingCloud/LocalControllerCLI/blob/master/docs/Charging-stations-over-SSH.md)
of LocalControllerCLI; a CSMS takes the same steps.

**Names are resolved by the station's name servers, and by nothing else.** The
host of a connection - WebSocket or SSH - and the host of a meter are looked
up with the station's DNS client, the one `dns` configures; the resolver of the
operating system is never asked. The connection test resolves the same way: a
name the station's name servers do not know ends the test there, rather than
being handed to the operating system to try anyway.

"Not reached" and "refused" are told apart by whether anything answered. An
attempt that ended before it could ask anything - nothing listening, a name
that does not resolve, a TLS handshake that failed - is answered by the
WebSocket client itself, with a 400 that looks like a real one but answers no
request. The station says it could not be reached, rather than send somebody
looking for a server that answered 400 and does not exist. And a back end that
comes back as one that will not have the station - its passwords changed, the
station removed from it - turns the connection away on its way back: it is
said to be refused, not promised to come back by itself.

A back end that takes the connection and then says nothing at all - a hung
process, a load balancer with nothing behind it - is given up on after five
seconds, with a 408 of the client's own making, and tried again like any other
that is not there yet. It used to hold the start of the station for ten
minutes and was never tried again.

**A connection is made when the station starts.** One written down, changed
or removed while it runs is written at once and connected, or hung up, at the
next start - and the page says so: beside a changed one, what was connected to;
below the list, one removed here that the station is still on.

    GET  /api/v1/status/connections
    {"timestamp": "...", "states": {"<id>": {"status": "lost", "since": "...", "said": "...",
                                             "url": "...", "attempt": 3, "nextAttemptAt": "..."}}}

"Since" and "next" are counted on the station's clock, which the answer
carries, and not on the browser's.

### Registering, and the nameplate

Once a BootNotification is on its way, and until the CSMS accepts it, the
station tells the CSMS nothing else: its security events and the events of its monitors wait in the
queue, and it sends no heartbeat. A CSMS that answers Pending may still ask
the station things, and is answered. Pending and Rejected come with how long to
wait before asking again; where that is 0, and where the CSMS does not answer
at all, it is a minute. Accepted comes with how often to send a heartbeat, and
what waited is sent.

**A BootNotification is sent when it is asked for**, and never because a
connection came up: after a restart of the OCPP side - a Reset of the back end,
**Restart now** and **Restart once idle** -, by a TriggerMessage, by **Register
again** on the page and by `send BootNotification` at the command line. Once
asked for, each connection registers on its own, and is asked again when it
comes back before it was accepted - one that got no answer asks at once, one
told to wait waits.

**The start of the program does not ask for one yet**; what else is to ask is
not decided. Until somebody does, `registration` below says `NotAsked`, and
the station, connected as it is, answers its CSMS and tells it nothing by
itself: no heartbeat, not how its EVSEs stand, and its transactions and
security events wait in the queue. So a station just started wants a
`send BootNotification`. A change of the EVSEs, or of the nameplate, builds
the nodes anew - they hang up and connect again - and asks for none either; one
asked for afterwards says `LocalReset` in OCPP 2.1 rather than `PowerUp`.

What the BootNotification says is the `nameplate` section:

```json
"nameplate": { "vendor": "GraphDefined", "model": "ChargingStationCLI",
               "serialNumber": "CS-0001", "firmwareVersion": "1.0.0" }
```

Every field may be left out: the vendor is then GraphDefined, the model
ChargingStationCLI, the firmware the version and commit the station was built
from, and there is no serial number. Each is held to what both OCPP 1.6 and 2.1
take - a vendor and a model of 20 characters, a serial number of 25, a firmware
of 50 - and to printable ASCII, which is all OCPP 1.6 takes.

The section may also give the station an identification:

```json
"nameplate": { "id": "DE*GEF*S0001" }
```

Both OCPP nodes of the station are then named by it - at most 48 characters of
printable ASCII, no blank. A program that makes a `ChargingStation` itself
may hand one to the constructor (`Id`), which holds where the file names
none. A station without one names its nodes `test01` (OCPP 1.6) and `test02`
(OCPP 2.1), as before. Whom the station says it is to a back end stays a matter
of each connection: the last part of the address it connects to.
`/configuration/nameplate` changes it, and says where each node stands:

    GET  /api/v1/configuration/nameplate
    {"vendor": null, ..., "said": {"vendor": "GraphDefined", ...},
     "registration": {"1.6": {"state": "Accepted", "since": "...", "interval": 300, ...},
                      "2.1": {"state": "Pending",  "nextTry": "...", ...}}}

### What the station says no to

The OCPP nodes the station is made of are also the partners the OCPP tests talk
to, and as such answer *Accepted* to much that nothing carries out. A back end
that is told so relies on it, so the station refuses what it does not do. The
list is `ChargingStation.NotSupported.cs`, and `HonestAnswersTests` holds the
station to it.

Answered with the error `NotSupported`, and why in its description - after the
rights are asked for, so that whoever may not ask is told that and not what the
station can do:

| OCPP 2.1 | why |
|---|---|
| `SetChargingProfile`, `GetCompositeSchedule`, `UpdateDynamicSchedule`, `UsePriorityCharging` | there is no smart charging |
| `NotifyAllowedEnergyTransfer`, `AFRRSignal` | no energy is fed back |
| `SendLocalList` | there is no local authorization list; `GetLocalListVersion` says 0 |
| `CustomerInformation` | the data of a customer is not looked for, and none removed |
| `PublishFirmware`, `UnpublishFirmware` | nothing is published for others |
| `NotifyCRL` | no revocation list is fetched |
| `CostUpdated` | no running cost of a back end is shown |
| `GetFile`, `SendFile`, `DeleteFile`, `ListDirectory` | vendor extensions: no files are kept for a back end |
| `SetDefaultE2EChargingTariff`, `GetDefaultChargingTariff`, `RemoveDefaultChargingTariff` | vendor extensions: tariffs come with `SetDefaultTariff` |
| `AttachCable`, `SwipeRFIDCard`, `SetCPVoltage`, `GetPWMValue`, `SetErrorState`, `TimeTravel`, `AdjustTimeScale`, `GetExecutingEnvironment` | vendor extensions of a simulator, over OCPP 1.6 as well |

Answered in the words the message has for it:

- **`GetChargingProfiles`** `NoProfiles`, **`ClearChargingProfile`** `Unknown` and
  **`ClearCache`** `Rejected`: there is no profile and no cache.
- **`ChangeAvailability`** of one connector of an EVSE that has several
  `Rejected`: they are in service and out of it together - see
  [Out of service](#out-of-service).
- **`Reset`** of one EVSE `Rejected`: the station restarts as a whole.
- **`GetTransactionStatus`** says of a transaction whether it is going on, and
  whether messages of it still wait - of one the station does not know, that
  neither is so.

### Commissioning over SSH

A commissioning tool may speak OCPP to the station on the node's SSH server,
where the `commissioning` section switches it on - as to a local controller, a
gateway or a CSMS of WWCP_OCPP, whose serving node it is part of:

```json
"commissioning": { "enabled": true }
```

Off where the file says nothing. `/configuration/commissioning` switches it on
and off at once, without a restart, and says where a tool connects and who is
connected; switched off, every tool connected is let go of:

    GET  /api/v1/configuration/commissioning
    {"enabled": true, "served": true, "sshServer": true, "url": "ssh://127.0.0.1:22348",
     "hostKey": "ssh-ed25519 SHA256:...", "subsystem": "ocpp@open.charging.cloud",
     "subprotocols": ["ocpp2.1", "ocpp2.0.1", "ocpp2.1cbor", "ocpp1.6", "ocpp1.6cbor"], "node": "test02",
     "permission": "commissioning:run", "tools": ["installer"], ...}
    PUT  /api/v1/configuration/commissioning    {"enabled": false}

The tool signs in as an account of the station with its own key and asks for
the subsystem `ocpp@open.charging.cloud`, which only an account that may run
`commissioning` gets - the installer and the system administrator. The node
of the version its HELLO chose answers it, as the CSMS would be: OCPP 2.1 or
2.0.1, or OCPP 1.6. A tool that offers `ocpp2.1cbor` in its HELLO speaks OCPP
2.1 as CBOR, in the binary messages of the subsystem; one that offers `ocpp2.1`
is spoken to in JSON, as before.

It is a networking node of its own, named after its account - not the CSMS.
A route is one per destination, and the newest connection takes it: a tool
connected as the CSMS would take the route to the CSMS from the connection the
station made, and with it everything the station sends the CSMS and every
answer it owes it, and leave it pointing at a closed connection when it went.
Under its own name it is answered what it asks, and the uplink keeps the rest.
So a HELLO naming another node than the account is refused, and so is an
account named like the CSMS or like the station.

Without a destination on the wire, a request that comes in over a connection
somebody else made is sent on to the CSMS - what a local controller does with
its stations' requests. A tool's connection is read as the station's line up
instead, as one the station made: what the tool asks is for the station.

The subsystem is one, with one handler, and who signed in says what comes: an
account is a tool, a WebSocket login with an SSH key a charging station - which
a station does not serve, so on a station the subsystem is the tools' alone.

### The station port: a back end that connects to the station

Where the station cannot connect to its CSMS or its local controller - behind a
firewall that lets nothing out, on a network only the back end reaches - the
back end connects to the station. OCPP stays as it is: the station is the charging
station, says that it started and is asked; only who opens the WebSocket is
the other way round. The `webSocketServer` section switches it on:

```json
"webSocketServer": { "enabled": true, "port": 9443 }
```

Off where the file says nothing. `port` serves every version of OCPP: the
station is two OCPP nodes, and the port hands each WebSocket by the
subprotocol it asks for to the node of OCPP 2.1 and 2.0.1 (JSON, and CBOR for
whoever offers `ocpp2.1cbor`) or to the node of OCPP 1.6. A port of its own for
OCPP 1.6, `port16`, is no more, and refused where a file still names it.

The station is an `OCPPServingNode` of WWCP_OCPP_Node, as a local controller,
a gateway and a CSMS are, and its station port is theirs: the whole section
`WebSocketServerConfiguration` - the interface, how a client may authenticate
(`clientAuthentication`), the subprotocols on offer, the TLS versions, the
logging - and the same pages, Station port, WebSocket logins and Accepted
chains. Where the file names no port it is 2351. What a station does not do of
it: it serves no charging stations, so a WebSocket under a name no connection
the other end makes is written down under is turned away; and it serves no
OCPP over SSH (`ssh` of the section is passed over), as its subsystem
`ocpp@open.charging.cloud` is the tools' that commission it.

```json
"webSocketServer": { "enabled": true, "port": 9443, "http3": true }
```

`http3` takes WebSockets over HTTP/3 as well, beside HTTP/1.1 and HTTP/2. Off
where the file says nothing: HTTP/3 is QUIC, and opens a **UDP** port of the
same number beside the TCP port - 9443/udp here -, which a firewall has to
let through as well. It needs TLS, so a certificate of the station port (see
**TLS** below); without, the server is served over TCP as before and the page
says why not over HTTP/3. It is what
a one-time password bound to its TLS session is checked over (see "Who gets
in" below).

`/configuration/ocpp-server` switches it and HTTP/3 on and off at once,
without a restart; the port, the interface and the subprotocols wait for the
next start, which `state.waitingForARestart` says. Beside what every node that
serves OCPP says of its station port, a station says who came in and is
connected, and the connections the other end makes:

    GET  /api/v1/configuration/ocpp-server
    {"enabled": true, "port": 9443, "http3": true, "clientAuthentication": [...], ...,
     "state": {"running": true, "tls": true, "url": "wss://0.0.0.0:9443", "http3Port": 9443,
               "http3Problem": null, "connected": ["csms-01"],
               "inbound": [{"id": "...", "description": "The CSMS", "name": "csms-01",
                            "ocppVersion": "OCPP2.1", "letIn": true}], ...}}
    PUT  /api/v1/configuration/ocpp-server    {"enabled": true, "http3": true}

`http3Port` is the UDP port the port takes WebSockets over HTTP/3 on now, null
where it takes none; `http3Problem` says why not where the file asks for it.

Whoever may change the connections may change this (`connections:edit`).

**Who gets in.** Nothing that is not written down, and it signs in as whoever
signs in at a station port does: with a **WebSocket login**. On the Connections
page a connection is written down with **The other end connects** ticked: its URL
is the one the back end connects to - `wss://station.example.org:9443/csms-01` - and
the last part of it the name the back end comes under. That name is the name
of its WebSocket login, on the WebSocket logins page
(`/api/v1/configuration/ocpp-server/logins`), and the login says what it signs
in with: a password (HTTP Basic), a TOTP secret, a key pin of its client
certificate - and its login group which of them, over which ways of client
authentication. The connection names nothing it signs in with: credentials of
the station, key pins and roots on it are refused, in the file as on the page,
and say what to do instead - they are what the station proves itself with, and
holds a server to, where it connects to. "Connect by itself" is what lets it in: off,
nothing comes in under its name, and one that is in is let go of, as it is
when its login goes or is switched off. A name that is not written down, a
wrong password, a name other than the login's, a login with no connection the
other end makes under its name - all are answered 401: a station serves no
charging stations. An address that signs in wrong ten times within a minute is
answered 429 until the minute is over, the right password included. The names
`CSMS` and `CentralSystem` are the station's own to say what it says by, and
nothing comes in under them.

A one-time password may be bound to the TLS session it is sent over, so that
one read on the way opens nothing anywhere else. Only the TLS of HTTP/3 hands
out what such a password is checked with: the back end is let in where the
port takes HTTP/3 (`"http3": true`) and the back end opens its WebSocket over
it, and nowhere else. Where the port takes none, the connection is not waited
for: the page says that it can not sign in, and why.

**With a client certificate.** By the pin of its key, on its WebSocket login:
the key is what is known, and what is written around it - the common name, the
dates, who issued it - is not looked at; it opens the login that pins it, on
its own path, and nothing else. Or by its CA: a certificate issued to the name
the back end comes under, of a chain the station port accepts - the Accepted
chains page (`/api/v1/configuration/ocpp-server/trust`) -, with or without a
login of that name, as for a charging station at any other station port; a
login it has decides by its group, and one with key pins is let in by them
alone. The back end may send the CAs between its certificate and the root
beside it, or the station port keeps them with the chain it accepts. A
certificate no connection the other end makes signs in with is refused at the
handshake. It needs TLS: without, nobody shows a certificate, and the page says
of a connection without a login that it can not sign in.

**What it is, once in.** One of the station's connections, like one it
made. The page shows it as *waiting* until the back end connects and as
*connected* from then on; the station answers what it asks, and registers with
it as with any other - see "Registering, and the nameplate" for when that is -,
after which it is told how the EVSEs stand and gets its heartbeats. Which back end is
in charge is decided as it always is - the oldest connection that is switched
on, whoever opened it: a back end that connects beside a CSMS the station
connected to earlier is registered with and answered, and is told nothing of what
the station says to its CSMS. When it goes, its routes go with it, and it is
waited for again.

**TLS.** The station port shows a TLS server identity of the station's
certificate store for the listener `ocpp` - one told no listener is every
listener's - or the carrier of a server key of it, made on the Server
identities page; not the web interface's for being the web interface's. It
speaks TLS where `clientAuthentication` names a way over TLS and there is such
a certificate, from the start on, and no TLS otherwise - which the log and the
page say, since a password then crosses the network in the clear.

**Nothing is forwarded.** A request that comes in is for the station. One
addressed to anything else is dropped, or refused where it wants an answer:
what a local controller does with the requests of the stations below it is
not a charging station's to do.


### Certificates

Everything this station believes, everything it presents in TLS and every
server it recognises is in one store - WWCP_Node's `CertificateStore`, the
same one a vehicle keeps, a directory of files with an `index.json` beside
them, `certificates` beside the configuration file - and is addressed by a
short handle, the first sixteen digits of its fingerprint, rather than by a
path. `/configuration/certificates` shows it in the three groups that behave
differently:

| | |
|---|---|
| believed   | TLS roots, client roots, and the V2G, Mobility Operator and OEM roots Plug & Charge checks a vehicle's certificate, a contract and an OEM provisioning certificate against. Any number of each may be on at once. |
| presented  | a TLS identity, with its private key, and the TLS server identity the web interface, the JSON API and the sign-in show over HTTPS where `web` says `"tls": { "certificate": "store" }` or the command line `--https` - looked after on the **Server identities** page |
| recognised | a server certificate: kept so that a time server or a name server can be held to it by its fingerprint, and never with a key |

What only a vehicle holds - its own certificate, its contracts, its OEM
provisioning certificate, the key it checks a tariff with - is not kept here:
the store refuses those kinds, and the page does not offer them.

A **TLS identity** is who the station is: to a meter, where its certificate
carries a SunSpec role, and to a back end it connects to - the Connections page
says which one each connection shows. There are two ways to one. It is
brought, with its key, on the Upload tab of `/configuration/client-identities`. Or
its key is **made on the station** and never leaves it, on the **New key**
tab of that page, and only its certificate ever travels: the key waits among
what the station presents, with two things to do with it - **Copy CSR**, for
whoever issues certificates, and **Send to CSMS**, which sends the request in
SignCertificate and has the certificate come back in CertificateSigned. The
certificate that comes back goes in on the Upload tab, without a key: it is
matched to the key whose request it answers, and the two are an identity like
every other from then on - switched, named, told what it is for, and chosen
for a connection. The key of a server of the station's own - its web
interface - is made the same way, on the **New key** tab of
`/configuration/server-identities`, to the template that asks what the server
is reachable as; its request is copied and not sent to the CSMS, which is
asked for who the station is to it and for nothing else. A certificate this runtime cannot load together with its
key - .NET has no key object for an Ed448 or an ML-DSA key today - is kept
beside the key and shown to nobody, and the page says so.

A signing request is made for a subject and a kind of key, and may ask for
more. A **template** is the profile it is made to: *TLS client* asks for a
client certificate and nothing else; *Modbus/TLS client (SunSpec)* asks for
the role its holder may play as well, in the role extension
`1.3.6.1.4.1.50316.802.1` a Modbus/TLS server reads. Beside `clientAuth` and
a signature, which every request asks for, further **extended key usages** -
by name, or as object identifiers - and **key usages** may be ticked;
what a kind of key cannot do is not on offer. What it is for and what it is
called once its certificate has come may be said with it.

A station of before kept the keys it connects with in `ocpp-client-keys/` beside
the configuration file. They are moved into the certificate store at the
first start that finds them - a key with its certificate as a TLS identity,
one whose request is still out among the keys that wait - and a connection
that showed one shows the identity it became. What was moved is removed
where it was.

The page has three tabs of its own: by usage, kind by kind in those three groups; every
certificate once, with every kind it is kept as; and the upload - a box that
certificates are pasted into as text or dropped on as files, PEM, DER or
PKCS#12, which says what is in it before anything goes in. One certificate may
be kept as several kinds at once - a self-signed identity as the TLS root its
peers are judged against as well - each switched on and off on its own, and a
kind or a usage of one's own may be made up at the upload. One this station
presents has to bring its private key. A TLS root and a server certificate are
told what they are for - the time servers (`nts`), the name servers (`dns`), or
with nothing said every use - at the upload and again later, because one root
may vouch for both and a root kept for the name servers vouches for no time.
The NTS and the DNS page offer, in a server's dialog, the ones kept for it. An
identity is offered the listeners it is shown on where a kind of node names
some; a station names none, so an identity here is offered no usage but one
written down of one's own. Copying
a file into the directory is a way to install one as well: the store reads the
directory at every start, and `POST /api/v1/certificates/reload` does it at
once.

Reading the store is `certificates:read`. Changing it - importing, switching
on and off, saying what a certificate is for, deleting - is `certificates:edit`,
the administrators' alone, as on the vehicle: a root is a decision about whom this
station believes, and somebody who can add one can make it believe a server
nobody else would. One thing in the store is no such decision, and is
`certificates:run`, which the operator (`cpo`) and the installer hold as well:
making a key the station connects with, sending its signing request to the CSMS,
bringing the certificate that came back for it - pasted beside the key, which
is matched to it by the node - and taking a key back that still waits for one.
The upload, where a certificate comes with its key and a root comes at all,
is the administrators'. A role of the configuration file that may change the
store may do all of this as well, whether it says `certificates:run` or not.
`CertificateStoreTests` holds the station to that, and to the
kinds it keeps; the store's own behaviour is tested in WWCP_Node.

### The certificate it shows its CSMS, brought over OCPP

After the first certificate nothing has to be copied by hand. Over OCPP 2.1
the station asks its CSMS for the next one, and the CSMS brings it:

| | |
|---|---|
| `TriggerMessage` of `SignChargingStationCertificate` | the station makes a new key - with the subject and the kind of the one it replaces - and sends its signing request in `SignCertificate`. The key never leaves the station. |
| by itself | where the certificate a `wss://` connection shows runs out within 30 days, the station asks when it connects, and while its connections stand - once a day at most |
| `CertificateSigned` | the certificate is taken where it answers a signing request made here, and rejected otherwise (`InvalidCertificate`, with a security event). It is answered first; two seconds later every connection that showed the old certificate is connected again with the new one. |
| a new certificate its CSMS does not let in | after 60 seconds without a connection the station goes back to the certificate it had. Both identities are kept; the old one is taken out on `/configuration/client-identities`. |
| `InstallCertificate` of `CSMSRootCertificate` | a TLS root of the certificate store kept for `ocpp` - on the certificates page, and vouching for the server of a `wss://` connection from the next handshake on. `GetInstalledCertificateIds` lists it, `DeleteCertificate` takes it out again; a root kept for every use is deleted on the page and not for the back ends alone, and one a back end was last believed through is not deleted while no other root vouches for it (`Failed`, `CSMSUntrusted`): install the next root, let the back end show a certificate of it, then delete the old one. OCPP 1.6 installs the same as `CentralSystemRootCertificate`. |

The name servers over TLS that are shown the same certificate (`certificateId` of
`dns.servers`) follow to the new one, each once it lets it in. One that only name
servers are shown is asked for in the same way, as a `DNSClientCertificate`, and is
shown to them alone; a CSMS that does not know this type refuses it, and they go on
being shown the one before. `EnrollCertificate` of that type gives a name server its
first certificate, or a new one at any time: its extension `name-server` names the
`servers` by their ids. The code is in `OCPPServingNode.NameServerCertificates.cs` of `WWCP_OCPP_Node`.

A certificate that came from a CA below the operator's root travels with the
certificates of the CAs between: brought with them - as a CA hands a chain back,
the certificate first -, the station sends them beside its own at every
handshake, and a CSMS that has never seen them builds the chain; brought alone,
it is shown alone, to a CSMS that knows them already.

On Windows, the TLS of the operating system sends along only what it finds in
a certificate store: the certificates of those CAs are written into the
intermediate store of the user the station runs as (`CurrentUser\CA`) when the
station connects, and stay there. Nothing is believed by being there - it is no
store of roots -, and on Linux nothing is written anywhere.

A certificate for a vehicle (`V2GCertificate`) is refused: this station keeps
no key of its own a vehicle is shown. Asking for a certificate over OCPP 1.6
is not built. `StationCertificateTests` holds the station to all of it against
a CSMS over TLS that asks for a client certificate; the code is in
`ChargingStation.StationCertificate.cs`, and in `Serving/OCPPServingNode.OwnCertificate.cs`
and `Connections/CSMSRootCertificates.cs` of `WWCP_OCPP_Node`.


## Meters

The meter of an EVSE is read over Modbus/TLS, as a SunSpec meter, once a second
- configured per EVSE on **Configuration -> Meters** and kept in the `meters`
section of the configuration file:

```json
"meters": [ { "evse": 1, "host": "10.0.0.5", "port": 802, "unit": 1,
              "identities": { "read": "…", "write": "…" },
              "tariffText": "001;EUR;0;35;0;0", "evseId": "DE*GEF*E0001*1" } ]
```

Whom the station is to a meter is a TLS identity of its certificate store whose
certificate carries a SunSpec role - one to read with, and one to write with,
because a meter decides by that role what its peer may do. Whom the meter is
believed to be is held to a certificate or a root, or learned the first time,
like a time server. The page also has a Modbus client that asks one request at a
time, as the identity for what it does.

What a meter is read for is its `purpose` - `gridConnection`, `generation` or
`other`, the default -, and `readingTimeout` how many seconds its last reading
counts without a new one (1 to 3600; by default three read intervals and the
five seconds of a timeout). A meter whose last reading no longer counts is
`unreachable`, with no reading. Both are set over OCPP - the variables
`Purpose` and `ReadingTimeout` of the meter's `ModbusTLSClientController`,
`meters.<n>.purpose` and `meters.<n>.readingTimeout` in OCPP 1.6 -, on the
page, or in the file. What the meter read last is there as well,
read-only and monitorable: `PowerImported` and `PowerExported` in W,
`EnergyImported` and `EnergyExported` in Wh, and `ReadAt`, all empty while no
reading counts (white paper "Secure Modbus", section 9.7.3); the page shows
the power and the energy, imported and exported, as long as the reading counts.

### Asking a meter

QueryModbus of the white paper
[QueryModbus](https://github.com/OpenChargingTechnology/Whitepapers/blob/master/SecureModbus/QueryModbus.md)
sends one Modbus request - a read (3, 4) or a write (6, 16) of registers - to
the meter of an EVSE, the way the station talks to it, or signed in otherwise:
as another TLS identity of the store, whatever its role; with a certificate or
key made for the request and thrown away; or with nothing - to show that a
meter refuses what it has to refuse. Over a WebSocket or SSH it goes over the
connection that is up, or one of its own. The meter is held to what its
configuration holds it to, but a query learns nothing, writes nothing down and
tells no security event: its answer is the report - the registers or the
exception, both PDUs, whom the station showed the meter and what it made of
the meter's certificate or host key -, and where nothing was sent, a reason
code says why.

A CSMS names the meter of an EVSE, or a meter by its id (`"meter"`) - here the
number of its EVSE, `"2"` for the meter of EVSE 2. A CSMS asks over OCPP 1.6 and 2.1, the command line with `querymodbus`, and
the Modbus client of the Meters page by choosing how it signs in - all three
get the same answer. There is no switch for writes: the certificate and the
role decide. While a transaction runs at the EVSE, the station checks the role
as well: a write goes only as a certificate whose SunSpec role is
GridServiceSunSpec or higher, or with the configured credentials over a
WebSocket or SSH, and is Rejected with `WriteRoleRequired` otherwise. One
query per meter at a time; a second is `Busy`.

### Sessions signed by the meter

This is what tells the meter of an EVSE from the meter of a grid connection
point. A meter at a grid connection point counts on and on. The meter of an
EVSE measures charging sessions, and under the German calibration law it is the
meter that signs what a session cost in energy - together with who charged and
on which tariff.

There is no standard for how a station tells it so. This station speaks the
session model of OpenChargingCloud's
[Modbus/TLS energy meter](https://github.com/OpenChargingCloud/ModbusTLSEnergyMeter):
model 64900, behind the meter's own models, whose README says it register by
register. A meter that has it is told, over one connection as the identity to
write with:

* when a session begins: the station's id for it, who charges - a card's UID as
  `ISO14443`, the contract as `EMAID` for Plug and Charge, nobody for a
  payment at the screen - the EVSE id (`CI`) and the tariff (`TT`): the
  default tariff of the EVSE as a Bonn profile, gross in cents (`001;EUR;`
  start fee, per kWh, `0;0`; `002` with an idle price per minute; `003` by
  the minute of charging), where it is in EUR, else the text of its entry;
* where the price of energy changes while it runs: to take a reading there
  (command `3`, OCMF `TX` `"T"`) - see [below](#where-the-price-changes);
* when it ends: to end that session. The meter answers with one OCMF document,
  signed, and the key it is signed with.

The station checks the document with ChargyCore against that key, keeps it in
`signed-sessions` beside the configuration file - one file a session, never
deleted - and lists it on the Meters page, where each document can be taken
away as an `.ocmf` file. `GET /api/v1/meters/sessions` gives the same, and the
`meters` event says when the latest session of a meter stands otherwise.

Nothing waits for the meter: a car is charged whether it could be told or not.
What could not be signed - no identity to write with, a meter without the
model, one that refused or could not be reached after five tries to end the
session - is kept as **not signed**, with why. A session the meter still
measures when the next begins - the station was restarted in the middle of one,
or could not end it - is ended first, and its document kept with the session it
belongs to where the station still knows it.

### Where the price changes

A CSMS never works out how much energy flowed before and after a change of the
price: it bills what the meter signed, and where the meter signed nothing at
the change, the energy across it at the lower price, with a billing error. So
the station has the meter take a reading there.

The tariff of a session is the default tariff of its EVSE when it began
(`SetDefaultTariff`), kept for the whole of it. From its prices of energy and
their conditions of the clock - the date, the day of the week, the time of day,
in the station's local time - and of the duration since the start, the station
works out the next moment the price of energy changes, to the second. A change
that hangs on the energy so far needs no reading: the CSMS cuts the energy
itself.

Ahead of that moment the meter is told it (`at`, UTC seconds); it takes the
reading by its own clock then. Three seconds after, the station reads it back
and tells the owner of the transaction - a TransactionEvent `Updated` with the
trigger reason `TariffChanged` and that reading, context `Other`, in OCPP 2.1; a
MeterValues in OCPP 1.6 - and tells the meter the next change. The readings are
signed at the end, inside the one document of the session: `B`, each `T`, `E`.
Each reading at a change carries the text of the period that begins, in the
same profiles, and the meter joins them in `TT` with `|`, oldest first - only
where the session began with a text, as the meter takes no text after one
begun without.

A meter whose session model is of before these readings (its length 11150 and
not 11162), or one with no room left in the document, is said in the log, and
the owner is told of the change all the same, with the station's own reading.

A CSMS of OCPP 2.1 gives a running transaction a new tariff with
`ChangeTransactionTariff`; one of OCPP 1.6 with the message of the same name
and content that OCPP 1.6 has here, of the transaction by the id the CSMS gave
it, its status info as OCPP 1.6 has it. That is a change too: the meter takes its reading
at once, the owner is told - `TariffChanged`, with the new tariff's id as the
`tariffId` of the transaction - and the next change is looked for in the new
tariff; what the meter was told for the tariff before is replaced by it. A
transaction without a meter that signs is told of its new tariff all the same,
without a reading. Refused: a transaction not running here (`TxNotFound`), and
a tariff in another currency than the one it is charged in (`NoCurrencyChange`).

## The display

A page with no sign-in on it, for the screen on the front of the station:
`http://<host>:2349/` by default, another port on **Configuration - Display**
or with `--kiosk-port <n>` (see [its port](#its-port)), `--no-kiosk` to leave
it out. It shows each EVSE with its label, whether it is free, reserved, charging
or out of service, what it is drawing against what it could, the shape and limit
of each cable, who is charging and their provider's name or logo, the QR code
to pay with, and a card symbol where there is a reader.

Three of the five ways a session can be authorised can actually begin at this
station today: a card held against a reader (`RFID`), a payment made at the
screen (`AdHoc`), and a card's UID held up by an app on the local app server
(`LocalApp`, see [below](#the-local-app)). `PnC` needs the vehicle to say who it
is over the cable, and `Remote` needs a back end to ask over OCPP; the display
can draw both, and nothing here can cause either yet.

### Quiet hours

A display in a car park runs at full brightness through the night at nobody:
electricity spent, light thrown where a neighbour may not want it, and wear on
the panel.

    "display": { "dimFrom": "22:00", "dimUntil": "06:00", "dimTo": 0.3,
                 "keepMoving": true, "port": 8049 }

The same section says whether the picture walks against burn-in (below) and
which port the display is on ([its port](#its-port)); the page has a card for
each, and each card saves the whole section, the rest of it as it was.

There is a page for it - **Configuration - Display** - at the same permission as
taking an outlet out of general use and as putting a line on the screen: all
three are statements about how this station presents itself to the people at it,
and none of them touches what the equipment is or what it may deliver. Which
hours are quiet is a fact about the site, and whoever runs the site is who knows
it, so it is the operator's and not the installer's.

It is saved as a whole and takes effect at the display's next poll, two seconds
later, with nothing restarted and nothing told: the answer the display reads is
worked out from the configuration whenever it asks. The page says whether it is
one of those hours at this moment, so that somebody setting them can see what
they have just done without walking round to the front of the station.

Which hours are quiet is a fact about the site and not about charging stations -
a motorway service area has none, a courtyard between flats has them from ten -
so the station is told rather than guessing, and a station nobody has told does
not dim: a screen that went dark on its own would be read as a fault. Both ends
or neither; a window that crosses midnight is the ordinary case and not a
special one; and the level is bounded below at a tenth, because a dark display
is one nobody can tell from a broken one and the person it turns away is the one
arriving at two in the morning.

**The station says whether these are quiet hours. The display says whether
anybody is there.** That split is the whole design. The answer the display gets
carries one number - how dark to go while nothing is happening, or null outside
the window - and the display keeps the other half of the question, because only
it can see a hand on the glass.

It wakes, at once and completely, for anything at all: a touch, a key, a card
held up, a plug going in, a hold placed or let go, a line a back end asked to be
read out. And it stays awake for two minutes afterwards, because somebody who
has just started a charge is still standing there reading what the screen says
about it.

What it deliberately does not wake for is a number moving. The payment code
turns over every half minute on its own and the power reading moves every second
a car is charging - a screen that woke for either would be at full brightness
all night with a car parked at it, which is the one case where nobody is looking
at all. Measured: dimmed to a quarter, a touch brought it to full in no time at
all, a card at an outlet brought it up again with nobody touching anything, and
with that car charging at 22 kW and the figure moving every second it was back
down to a quarter two minutes later.

Going down takes two seconds and coming up takes none, which is the one place
the earlier trap has a proper answer: `--dim` is *registered* with `@property`
as a number, so the custom property itself is what transitions and the
brightness filter follows it. An unregistered one cannot be animated at all -
and, as the walk above found out the hard way, a transition declared on
something that depends on one does not merely fail to glide, it stops the change
from applying.

### Its port

The display is on 2349 unless it is told otherwise, and there are two ways to
tell it. `"port"` in the display section - **Configuration - Display** writes
it - is the display's port at every start. `--kiosk-port <n>` wins over that
for the start it is given to: a switch given at a start is the more deliberate
statement, and it is the way back up when the port in the file is one something
else has taken. The page says what the command line gave, and what the next
start will do.

A port saved on the page **moves the display at once**, while the station runs.
The new port is bound first and only then written down, so a port something
else has - or the web interface's, or the local app server's - is refused with
the reason, the display stays where it is, and the file keeps a port the next
start can have. The old port is not dropped either: a screen in the car park is
pointed at it, and dropped, it would show a page nobody answers for until
somebody walked out to it. It answers for another 30 seconds, as before plus
where the display went (`"movedTo"`), and the display page goes there by itself
- the same host, the new port. A screen reached through a proxy or a forwarded
port is one whose address the station cannot know, and has to be pointed at the
new one by hand. A section saved only for its hours moves nothing: a display
the command line put somewhere else stays there.

### Nothing stands still, and nothing stays old

A charging station's display shows the same thing for months: the operator's
name in the same corner, the same letter over the same outlet, the word for
"free" in the same place. A panel left like that keeps it - as a ghost on an
LCD, permanently on an OLED - and no amount of software brings it back
afterwards. So the whole picture can walk a small ring: eight places around
the middle, a step every three quarters of a minute, about thirteen pixels on a
1080p panel and the same fraction of any other. Six minutes for a full circuit,
every place visited as often as the others, and never a step of nothing.

**It is off unless it is switched on**, with `"keepMoving": true` or on
**Configuration - Display**. It used to walk on every station, and a step was a
jump of the whole screen that somebody standing in front of it saw as the
display twitching. Against a ghost on a panel that keeps one it is worth it; on
a panel that keeps none it is only a screen that moves. Switched off, the
picture goes back to the middle at the display's next poll.

It is done by moving padding from one side of the display to the other, not by
shifting the whole thing, and that is the part worth knowing. The sum of the two
sides never changes, so **no card changes size** - which matters because a card
crossing 380 px of height stops drawing its payment code, and a display whose
cards breathed by thirteen pixels every minute would make codes come and go.
Measured over a hundred seconds: two steps, the padding moving 21.6 px to
8.64 px and 27 px to 39.96 px, and the box the cards live in exactly
1866x1037 at every one of fifty-nine samples. It also keeps this from becoming
the containing block of the card dialog, which is fixed to the screen and should
stay fixed to the screen.

**A step glides.** It used to jump, and the reason is a trap worth recording: a
property whose value varies only through an *unregistered* custom property is
one Chrome will not animate - and with a transition declared on it, it does not
apply the change at all. Measured: the step arrived, the custom property read
back as -1, and the padding sat at 2vmin four seconds later; removing the
transition moved it the same instant. A jump of thirteen pixels once a minute
was thought invisible from where this is read, and a glide a dependency for the
day somebody could see it jump. Somebody did. Now `--drift-x` and `--drift-y`
are registered with `@property` as numbers, as `--dim` is, and the numbers
themselves transition: over fifteen seconds, a second at a time, a fifteenth of
the step each - under a pixel on a 1080p panel. In steps rather than smoothly
because a smooth glide is a page laid out sixty times a second for fifteen
seconds on hardware that is often the smallest that will run a browser, and a
step a second is one laid out fifteen times that nobody sees either.

**And the display notices when the station has a newer one.** Nothing ever
reloads a panel: one that came up in March is running March's page in December,
whatever has been installed since, and the only thing that would notice is the
panel itself - which nobody looks at until something is wrong with it. So every
five minutes it asks for the page it would be given now and compares the bundle
that page names with the one it is running. The name carries a hash of its
contents, so it differs exactly when the display has been built again.

Three things keep that from becoming a screen that restarts itself for ever. It
only reloads towards a page that looks like this station's display, never
towards a captive portal or a proxy's apology. It writes down what it reloaded
for and will not do it twice - a note that survives the reload, because
surviving the reload is its whole job. And where no note can be kept, it does
not reload at all. Measured by serving it a page naming a bundle it was not
running: one reload, and then three more checks against the same answer with no
second reload.

### What is held down by a test

Everything above was found by driving a real display and measuring it, which
catches things a test never would - how large a code is drawn, what fills a
card, whether a button can be hit with a thumb. It also vanishes the moment the
browser is closed. `KioskTests` pins what is underneath: what the station says,
and what it lets happen.

It pins what has actually been wrong, which is not the same list as what could
be wrong: the payment code never being absent, being the one of the slot it is
in to its last second, and the one before and the one after it being taken and
none further; an outlet taken out of service keeping the car that is already on it; the
card that started a session still being able to stop it; somebody else's card
being turned away for the right reason; an outlet charging under a scheduled
close still counting as charging to OCPP's display messages; a payment code this
station did not issue starting nothing; the one on the display starting a charge
under the operator's own name; a payment not being able to take an outlet
somebody is holding; and neither starting nor stopping being reachable without
signing in or from the display's own port. That the picture stands still unless
it is told to walk; that a port saved on the page moves the display at once, the
old port saying where it went and let go after the handover; that a port
something else has, or the web interface's, is refused with the display left
where it was and nothing written; and that at a start the command line's port
wins over the file's. And that the shared secret never appears in what the
display is sent - asked of the whole answer as text, because the way it would
get out is a field nobody thought about.

The page has its own, for the part of it that is a decision rather than a
drawing: how many columns the outlets go in, which notices are shown this turn,
and whether a payment code is still worth putting on a screen. Those three moved
into `kiosk-rules.ts`, which touches no document, reads no clock and knows
nothing about a browser - everything it needs is handed to it - and
`kiosk-rules.test.ts` asks them directly.

    npm test           in ChargingStation/Frontend

Node's own runner reading the TypeScript as it stands: no bundler, no browser,
and no dependency that was not already here. Sixteen tests in a sixth of a
second. They pin the two rules that were written this month and verified by
watching a screen - that four notices demanding the front cannot take it all,
that each of them still comes round, that the ordinary ones keep a place
whatever is marked important, and that two outlets go side by side on a wide
screen and above each other on an upright one.

Each of those was broken on purpose afterwards to see the tests fail: reverting
two of the fixes turns seven of the fourteen red on the station side, and
putting the two old display rules back turns five of the sixteen red on the
page - which is the only evidence a passing test ever offers that it was worth
writing.

One thing the fixture had to work around. The clock it hands the station starts
at the real now rather than at a date somebody picked, because the OCPP node
inside the station still reads a system clock of its own: a station moved to
last March finds its reservations already expired and its sign-in already over.
That is worth fixing on its own and is not a display problem.

### A reader that cannot read says so

This station has a driver for exactly one kind of RFID reader, and it warns at
every start about any other: *it is configured, it is shown, and it will read
nothing*. The display was not saying it. It drew the same quiet "Card" label
next to a reader with no driver as next to a working one, so somebody walked up,
held their card against the housing, and nothing happened - after a screen had
told them that was the way to charge.

It now says *card reader out of order*, in the colour a card uses for out of
service, on the outlet's card or in the footer depending on where the reader is.
Not hidden: the reader is a physical thing on the front of the station and
somebody will try it whether or not this screen mentions it. What a screen can
do is tell them why nothing happened.

The field it reads was already on the wire and had been ignored since the
display was written - the station knew, the answer said so, and the page threw
it away.

### The other end of the QR code

The code on the display is only half of a payment: somebody scans it, pays
somewhere, and then something has to tell this station to start charging. Until
that existed, the only session this station could begin was a card one - so
`AdHoc`, the word the display has for paying at the screen and the one case
where the name over a session is the operator's rather than a provider's, could
be drawn and could not happen.

    POST /api/v1/sessions/webpayment   {"evse": 1, "totp": "IByMnF0JnxcD"}
    POST /api/v1/sessions/stop         {"evse": 1}

The proof is the one-time password out of the URL that was scanned, checked
against this station's own secret rather than taken on trust, and against the
same three the display is drawn from - the one before, the one now and the one
next - so a payment that took a few seconds still works and a photograph of
yesterday's screen does not. It is compared in fixed time: the route is behind a
sign-in, so a timing oracle is a small thing, but comparing a secret carefully
costs nothing.

The password is not a door on its own. Both routes sit on the administrative
API, behind the sign-in, and need the same permission as holding an outlet for
somebody - both are statements about who may use an outlet next, and both are
the operator's to make. A payment back end signs in like anything else. The
password says which screen was read; the sign-in says who is allowed to state
that a payment happened. Neither route is on the display's own server: starting
and stopping charges is not for whoever is walking past.

A payment is turned away for an outlet that is out of service, already charging,
held for somebody else, or not there - a hold is against a card and a payment
carries none, so letting one in would hand somebody's outlet to whoever paid
fastest. Stopping exists because these sessions have no other way to end: a card
session is stopped by the card that started it, and one paid for at the screen
has no card to hold up again.

### Why a second server and not a second page

Everything on the display is public by design, and the machine it is shown on is
a screen bolted to a charging station in a car park. Somebody with a keyboard, a
USB port or a way out of a browser's full-screen mode is standing at that
machine, and whatever that machine can reach, they can reach.

A page on the main server would mean the display and the administration share an
origin: the sign-in form, the session cookie and every configuration route are
one URL away from the screen, and keeping them apart would rest on every route
being correctly gated, for ever, by everybody who adds one. A second listener
makes it a property of the deployment instead of a property of the code - and,
the part that actually matters, it can be **bound to a different address**: the
display on the screen's own network, the administration on the maintenance side,
neither reachable from the other's wire. That is a sentence somebody can check
with a port scanner, which "we reviewed the handlers" is not.

    $ curl -s -o /dev/null -w '%{http_code}\n' http://localhost:2349/api/v1/configuration
    404

The cost is one more socket: the same process, the same station object, the same
log, and a second entry point in the bundle so that the file a screen in a car
park downloads does not contain the sign-in form and every configuration page.

The display can read, and it can do exactly one thing: hold a card against a
reader whose cards are typed in. A station with only real readers configured has
no write on that port at all, and the refusal is by what the reader is rather
than by who is asking - which is the only kind of rule that holds where there is
no sign-in.

### Out of service

There are two switches, and somebody can charge where both are on: one for the
station as a whole (`"availability": { "operative": false }`) and one for each
EVSE (`"operative": false` in `evses`). The page of the EVSEs turns both, and so
does a back end whose rights include `availability`, with a
`ChangeAvailability`:

| asked for | turned |
|---|---|
| OCPP 2.1, no EVSE | the switch of the station |
| OCPP 2.1, an EVSE | the switch of that EVSE |
| OCPP 2.1, the only connector of an EVSE | the switch of that EVSE |
| OCPP 2.1, one connector of several | none: `Rejected` |
| OCPP 1.6, connector `n` | the switch of EVSE `n` |
| OCPP 1.6, connector `0` | the switch of the station and that of every EVSE |

The switch of the station is kept apart because OCPP 2.1 wants it so: a back end
that takes the station out of service for a night and into it again leaves an
EVSE out of service that somebody is repairing. OCPP 1.6 does not: its connector
`0` is "the charge point and all its connectors", and `Operative` there puts the
EVSE under repair into service as well.

A switch is written to the configuration file before the answer goes, so it
stays turned across a restart; where the file cannot be written, the answer is
`Rejected` and nothing changed. Neither the OCPP nodes nor the connections are
touched by it, whoever turned the switch.

### Reservations

`reserved` on the display is OCPP's: a `ReserveNow` makes it, a
`CancelReservation` or its own expiry date ends it, and it is kept in the
OCPP 2.1 node rather than beside it - a second list would be a second opinion
about whether an outlet is taken. The station answers as OCPP expects:
`Rejected` for a request it cannot make sense of (an EVSE it does not have, a
date already past, a plug that outlet does not have), `Unavailable` for an
outlet out of service, `Occupied` for one that is charging or already held.
A reservation naming no EVSE is a promise that one will be free, and is refused
when none could be.

**Taking an outlet out of service does not pull anybody's plug.** It used to:
setting `operative` to false while a car was charging ended the session on the
spot, and the display went from "charging" to "out of service" with the cable
still in the car. The reasoning was the one that is right for a *reservation* -
a promise this station can no longer keep - and wrong for a session, which is
not a promise but a car on a cable. OCPP says the same thing in its own words:
a `ChangeAvailability` arriving during a transaction is answered `Scheduled`
and takes effect when that transaction ends. And it is what an operator means
when they tick the box the evening before the work.

So it now takes effect in three steps. At once: no new session, no new
reservation, and every reservation that was held for later is let go of, out
loud. Meanwhile: the car keeps charging, the display says `charging` and adds
one line under it - *out of service after this session* - which is the one
thing the person on that cable needs to know and nobody else does. And the card
that started the session can still stop it, which took its own fix: the
out-of-service check sat in front of the stop branch, so the driver would have
been the only person unable to end their own session. When they unplug, the
outlet is out of service, with nothing further to do.

Measured end to end: session survives the change and keeps drawing, a different
card is turned away with *another card is charging here* rather than *out of
service*, the same card stops it, and the outlet is `inoperative` on the next
poll. A reservation for it is refused throughout.

A held outlet shows no QR code - somebody paying at the screen would be buying
an outlet that belongs to somebody else - and it lets exactly one card in: the
one it is held for, or one of its group. The right card starts charging and
takes the reservation up; the wrong one is turned away with the time it runs
out at. **The display never shows the token it is waiting for**: a screen in a
car park printing somebody's card number is printing it for everybody walking
past, and the way to prove the outlet is yours is to hold your card against the
reader.

A reservation that names **no** EVSE is a promise that one outlet will be free
rather than a claim on any particular one, so it is shown where it is true -
across the heading of the display, not beside an outlet it would be saying
something untrue about. It carries its own button and is let go of the same way.

The display can also let a reservation go: a held outlet carries a "Cancel
reservation" button, and pressing it asks for the card. That is the whole of the
authorisation, and it is the only kind there can be on a port with no sign-in -
anybody may press the button, only the card gets anywhere. A card that is not
the one is refused without being told how close it was - and for the hold over
the whole station the refusal does not even say that there is one, because a
card somebody else's promise is none of is a card that should not learn it
exists. So the two things the display can change are the same gesture with the
same proof: what you may do here is what you can hold up, not who you say you
are.

Nothing is connected to a CSMS yet, so `POST /api/v1/reservations` builds a real
`ReserveNowRequest` and hands it to the same method the incoming OCPP handler
calls. It is a way in, not a second implementation - the day a CSMS does
connect, it is the same code answering it. Holding an outlet takes it out of
general use, which is the same kind of statement as taking one out of service,
so it is the operator's.

Reconfiguring the EVSEs rebuilds both OCPP nodes, and a new node starts knowing
nothing - so what is charging and what is held is carried across. (A switch alone
rebuilds nothing.) A corrected number is the same station and both survive; a
change to the
hardware is a different station, and a reservation for "EVSE 2" would afterwards
be a promise about something else, so those are let go of and said so about in
the log.

### The clock, and what it is worth

The display carries the time, and under it one line saying what that time is
worth. Two different questions, and a charging station has to keep them apart.

The time shown is the station's **own system clock**. Whether it is any good is
answered by asking servers that know - and **this station does not set its
clock from the answer**. It measures the difference and reports it. Stepping the
clock of a machine that meters energy and writes signed records is not something
a background task does by surprise: a jump backwards puts two readings out of
order with nothing in the record to say why. Measuring is the part that can be
done safely and the part that tells somebody whether there is a problem.

**It asks a group, not a server.** `nts.servers` is a list, and by default it
is the PTB's four, of which `nts.minServers` - two - have to answer before the
group has a time at all. One host being rebooted no longer leaves this station
without a check, and two servers that agree catch what one server cannot: one
that is wrong rather than absent. What the check reports is what the servers
that answered and authenticated agree on, with a line for each of them, so a
failure says which of the four failed and how.

Every key of the `nts` section, and what it is when absent:

| Key | Default | |
|---|---|---|
| `enabled` | `true` | whether to ask at all |
| `servers` | the PTB's four | a list, see below |
| `minServers` | `2`, or all of them when fewer | how many must answer for the group to have a time |
| `maxDeviationSeconds` | `60` | how far apart they may be before it is written down |
| `hostname` | - | one server instead of a list |
| `ntsKEPort`, `ntpPort` | `4460`, `123` | for that one server |
| `timeoutSeconds` | `10` | per request |
| `checkEverySeconds` | `900` | how often the clock is checked |
| `legalTimeAuthority` | - | who the operator says stands behind it |
| `legalTimeToleranceSeconds` | `1` | how far off the clock may be |
| `legalTimeMaxAgeSeconds` | `3600` | how old the last check may be |
| `offsetReportingThresholdSeconds` | `5` | how far off a check may find the clock before the CSMS is told; `false` for never |

Servers sharing a priority are **one band** and are asked together; a lower
priority is asked first. The four it asks by default share one, because they are peers -
putting them in separate bands would say something about them that is not true.
An entry may be a bare host name or an object saying more:
`{ "hostname": "time.local", "priority": 0, "ntsKEPort": 4460, "enabled": true }`.

Servers that disagree by more than `nts.maxDeviationSeconds` (sixty by
default) are written down rather than acted on. The disagreement belongs in the log,
and the time is still a time.

A section naming a single `hostname` and no list becomes a group of one, which
is what every file written before there were groups says, and it keeps working.
A group of one is held to a quorum of one, and a section asking two of it is
refused. A list without `minServers` is held to two, as the default four are,
or to all of its servers when it has fewer switched on.

A section mentioning neither leaves the servers alone rather than quietly
reducing four to one, and one mentioning nothing but `minServers` or
`maxDeviationSeconds` holds the servers the station already has to it. A quorum
those servers could never reach is refused: at the start, before anything is
asked, and over the API, before anything is written into the file.

**"Legal time" is never guessed.** Nothing here can tell from a hostname whether
a server disseminates a country's legal time - that is a fact about an
institution, not about DNS. So the operator says so in `nts.legalTimeAuthority`,
and the station then repeats that claim only while it can stand behind all four
of:

| | |
|---|---|
| the claim exists | `legalTimeAuthority` is configured |
| checking is on | NTS is enabled |
| it was actually checked | and recently - `legalTimeMaxAgeSeconds`, an hour by default |
| the clock was close | within `legalTimeToleranceSeconds`, a second by default |

Any one of them missing and the display says the time is unverified **and why**:
`no time authority configured`, `time checking is switched off`, `not checked
yet`, `last check too long ago`, or `clock is -347 ms out`. A true statement
about a station that has not checked is worth more than the word "legal" over a
clock nobody verified.

A check that finds the clock at least `offsetReportingThresholdSeconds` off -
five seconds unless said otherwise, whole seconds up to a day, `false` for
never - is written into the metrological log as security critical, and the CSMS
is told `SettingSystemTime`. It reads and writes the threshold as
`ClockCtrlr.TimeAdjustmentReportingThreshold`, and OCPP 1.6 as
`ntp.timeAdjustmentReportingThreshold`, where "" is never. That is told once,
and again only after a check found the clock closer: the station does not set
its clock, so an offset stays until the operating system corrects it.

The check runs by itself every `nts.checkEverySeconds` (fifteen minutes by
default), the first one a minute after starting - everything else is still
coming up, and a display that says "unverified" for a minute after a start is
telling the truth. A new interval, and switching NTS off or on, reach a running
check at once.

What the display is told about the clock - the time, against which group it was
checked and how many of it had to answer, how long ago and how far off, and
whether all of that adds up to legal time and why not - is also served at
`GET /api/v1/clock`, to anybody signed in, as the status is. Nothing there can
be changed; that is the NTS page's.

A host name written back into the file carries the root label -
`ptbtime1.ptb.de.` - because that is the absolute form it was parsed into, and
not a stray character. What the station prints for somebody to read drops it
again.

The digits tick in place rather than through a redraw, and the time comes from
the station's clock carried forward by the difference between two readings of
the screen's own - so a screen whose clock is hours out still shows the
station's time to the second.

### Display messages

OCPP 2.1's `SetDisplayMessage`, shown where it says it should be shown. Three
things decide that, and all three come from the message rather than from the
screen:

| | |
|---|---|
| **when** | a start and an end; a message whose time has passed is not a message |
| **where** | no EVSE means the whole housing, an EVSE means beside that outlet |
| **what is happening** | `Charging`, `Idle`, `Unavailable`, ... or nothing, for always |

So "unplug before you leave" is written once, for the charging state, and is on
screen exactly while somebody is charging - not before, not after, and not at
the outlet next to them.

**They stack.** A station holds as many as a back end sends, and the priority
says how they share the screen: `AlwaysFront` and `InFront` stay put,
everything else takes its turn, about seven seconds each, in a fixed order so
that a message does not lose its place when another arrives. A screen that can
only ever show one line has to be taken apart the first time a second message
arrives, which is why this was built with the second one in mind.

This station shows text and says so: `ASCII` and `UTF8` are accepted, `HTML`,
`URI` and `QRCODE` are refused with `NotSupportedMessageFormat` rather than
accepted and quietly dropped. A message for an EVSE it does not have is
`Rejected`. A message arriving under an id it already holds **replaces** it -
that is a back end correcting or extending a message, and refusing it would
leave no way to change one except to clear it and hope nobody reads the screen
in between.

`POST /api/v1/messages` builds a real `MessageInfo` and hands it to the same
method the incoming OCPP handler calls, for the same reason the reservations do.
Saying something on the front of the station is the operator's to do.

### What drives it

The status of an EVSE comes from its own configuration, from OCPP's
reservations, and from the sessions;
the QR code is a real one-time password over the configured secret. A session is
started and stopped by a card at a reader, by the back end
(`RequestStartTransaction`, `RemoteStartTransaction` and their stops), by a web
payment, by a charging ticket and by the local app. Of the card readers only
the fake one has anything behind it today, so nobody starts a session with a
real card yet.

**The power figure is simulated and says so**, on the screen and in the JSON -
unless the meter of that EVSE is read, see [Meters](#meters); then it is what
the meter measures. A dash where the power should be would be honest and useless
to look at; a number that pretends to be a meter reading would be useful and a
lie.

The page polls every two seconds rather than holding an event stream open. A
display is the one client where a dropped connection must not be noticed by
anybody: polling recovers by itself, and by the time somebody walks up to the
screen it is right again.

**It is exactly the screen, never more.** A display has no scroll bar and nobody
in front of it to use one: anything below the fold does not exist. Six outlets
on a 1080p screen used to put the second row half off the bottom, and the
station looked like it had four. Checked at 1920x1080, 1080x1920 portrait,
1024x600 and 800x480, with six outlets in every state at once - nothing
overflows and nothing scrolls.

What gives way as the cards get shorter is decided rather than left to the
browser. Each card is measured against its own cell, and below about 420 px
there is no room for a code a phone could read - so none is drawn, because an
unreadable code is worse than none: somebody tries, fails, and blames the
station. Below 400 px everything moves closer together, and on an outlet that is
busy the plug list goes first, since it is the one thing nobody standing there
can act on. The outlet still says whether it is free, which is what matters from
three metres away.

**Two outlets, wide, and high resolution.** That is the display this is built
for, and the numbers below are measured on it. Everything still works on a small
panel or a portrait one - there are floors and a fallback for both - but where
the two pull in different directions, this one wins.

**What is on a card is measured against the card, not against the screen.**
Sized in vmin, a station with two outlets drew them in the type of a station
with eight: on 1920x1080 each card came out 922x854 with a 28-pixel status word,
16-pixel plug labels and a 238-pixel payment code on it - a card three quarters
empty, in a size nobody reads from three metres. The card is already a
container, so its contents are now given in hundredths of its shorter side, and
the same markup is small when there are eight outlets and large when there are
two without anything having to be told which. The numbers are calibrated so that
six outlets on an 800x480 panel come out exactly as they did before: that case
was measured and fixed, and this was meant to change the others.

Floors, and **no ceilings**. A browser on a high-resolution panel usually runs a
CSS pixel per physical pixel, so the same 64 px of type is half the size it
would be on a 1080p panel of the same diagonal - which means a ceiling in pixels
punishes exactly the screen this is for. With the ceilings I first wrote in, a
3840x2160 panel drew a 120 px name and a 420 px code on a card 1844 px wide and
left a tenth of the card empty. Without them: 217 px, and the code is limited by
the card and nothing else.

**How many columns is decided by the page, not the stylesheet.** It used to come
from a minimum column width with one exception written out by hand - two outlets
always side by side - which is right on a screen wider than it is tall and wrong
on one turned upright: two outlets on a 1080x1920 panel came out 502 px wide and
1694 tall, a column of air with a letter at the top of it. The page knows how
many outlets there are and what shape the screen is, tries every arrangement,
and takes the one whose cards come out closest to square, with a small penalty
for leaving a hole in the last row - a clean three by two reads better than four
and two. It is written straight onto the grid, so a screen being turned costs no
redraw and takes nobody's keyboard away.

**The payment code is large and in the middle of the card.** It takes the whole
of the card the words did not need and sits in the centre of it - about two
fifths of the card's width at every size measured, which is one code growing
with the screen rather than a number written down anywhere: 380 px at 1920x1080,
507 px at 2560x1440, 763 px at 3840x2160.

Putting it beside the words instead of under them makes it bigger on paper and
looked wrong on the screen: the code off to one side, "bis zu 150 kW" broken
across two lines next to it, and the bottom third of the card empty. Under the
words and centred is what a card this shape wants.

Three things had to be true for that, and each of them was measured rather than
assumed. The words are exactly as tall as what they say - as a growing element
they competed with the code for the card and won, leaving the code 158 px on a
card 854 px tall. The code is the one part that gives, so it can never be pushed
off the bottom when the type above it grows - as a fixed fraction of the card's
height it was, overflowing both cards on a 1920x1080 screen with the line under
it cut in half. And it is centred by its block rather than by its own margin:
`margin: auto` on a flex item swallows the free space instead of handing it to
the item, which collapsed the code to 150 px.

**A card nobody can use fills with nothing.** The rule below says what stands in
the middle of a card that has no payment code on it, and it first said "the
power reading" for every one of them - which on an outlet that is out of service
put *up to 150 kW* in large type in the middle of something that cannot deliver
a watt, and did the same on a card the screen had not heard about for half a
minute. Both now stay sparse on purpose: dimmed, a grey stripe, and a heading
that says so. That is the whole message, and an empty card under it is the right
amount of nothing.

Out of contact the power reading goes as well. A figure to a tenth of a kilowatt
printed beside the word "not known" is two answers to the same question, and it
is the one part of a card that reads as live because it moves. What the cable
can carry is a fact about the equipment, so that is what is left standing. Who
was last charging there stays too - a name does not read as a measurement, and
the heading over it already says how much the screen knows.

**The code has the white border a code needs.** Every round above measured how
large it is drawn; none of them asked whether it can be read. A QR code needs
four modules of white all round it - the quiet zone - and this one had none of
its own: the encoder was told `margin: 0`, so the dark modules ran to the edge
of the code's own box, and the only white around them was a CSS padding that
knows nothing about how large a module is. Measured on a 1920x1080 screen:
**1.83 modules**, with the dark card immediately outside that. Too little white
is what makes a code read on one telephone and not the next, and whoever put the
station up never finds out.

The library's own default is exactly the four modules the standard asks for; it
was being overridden. Now the quiet zone lives inside the code, where it is
counted in modules and comes out right at every size: 4.00 modules at 1024x600,
at 1920x1080 and at 3840x2160, with the code itself 160, 298 and 582 px across.
The CSS padding is gone with it - it was drawing white that is now already
there, and taking width from the code to do it.

While there, the drawing itself was checked rather than assumed: the path the
page renders was compared against the same library encoding the same URL outside
the browser. Same module count, same box, same 11809 characters, same
fingerprint. The encoding was never the problem.

**A card with no code has the same hole in it, and the reading fills it.** An
outlet that is charging or held has nothing to scan, which used to leave its
words at the top and two thirds of nothing under them. The power reading now
takes that space and sits in the middle of it, so the two kinds of card mirror
each other: the code on one, the figure on the other, both large, both centred.
It has to be said in two places - a card too short for a code still has the
element, only hidden, so it is not the same question - which cost one round of
looking at an empty card at 800x480 to notice.

**Held for somebody, the notice is what stands in the middle.** The rule above
first put the power reading there on every card with no code, which on a
reserved outlet meant "up to 22 kW" floating alone in the centre while the
notice that somebody standing there needs - how long it is held, and to hold
their card against the reader - sat squeezed against the bottom edge. A card
knows which it is, so it is asked: with a reservation on it, the notice fills
the card and the power goes back to being a line under the heading.

**No back end can take the screen away from the outlets.** Four notices that all
asked to stay at the front took 542 px of a 1080 px screen - half of it - and
left the two outlets 268 px each with no payment code on either: a charging
station that had stopped saying how to charge at it. OCPP lets a back end ask
for the front, and on a fixed screen that cannot be given to everybody at once.

So one place on the screen shows two notices at a time. Nothing is dropped for
it: when more ask for the front than there are places, they take turns at it,
and one place is always kept for the ordinary cycling ones so that marking
everything important cannot push them off. Measured with four pinned and one
cycling: the band went from 542 px to 179 px, the outlets from 268 px back to
654 with a 289 px code each, and all five notices came round inside forty
seconds. Under all of that the band will not take more than a quarter of the
screen whatever the rule above ever becomes.

**And no notice can take the card away from its payment code.** The two share a
card's height and only the code gives, so one 195-character message on one
outlet took its code from 304 px down to 134 - under the 150 px a phone can
read - on a card still saying "scan to charge". A card's message now says what
fits and ends in an ellipsis when there is more; anything long enough to need
the room belongs in the band across the top, which has the width of the screen
for it. With a long message on both outlets *and* a band above them, the codes
stay at 197 px.

**A display message is meant to be read from where the cars are.** The
operator's own sentences were the smallest type on the screen: 26 px for the
station's band and 23 px for an outlet's on a 1920x1080 panel, which is a notice
for somebody at arm's length. The station's band is measured against the screen
because it spans the screen, an outlet's against its card like everything else
on one, and both come out at 36 px there and about 72 px on a 3840x2160 panel.

Below 380 px of card height there is no code worth drawing: one under about
150 px is one a phone will not read, and an unreadable code is worse than none -
somebody tries, fails, and blames the station. The outlet still says it is free,
which is the part that matters from three metres away. Six outlets on a
1920x1080 screen sit just above that line and show a 179 px code each.

**The payment code never goes away.** Measured on the wire: with a thirty-second
validity the station answered `qrCode: null` for four seconds out of every
thirty - twice a minute, for as long as it stands there - because it would not
hand out a password with less than five seconds left on it, for fear of a code
somebody photographs and then cannot use. That fear was unfounded: TOTP is
verified against three - the one before, the one now and the one next - so a
code read in its last second is still paid with for the whole slot after it.
For a while the station showed the next password in those five seconds instead;
now it simply shows the password of the slot it is in, to its last second. So
the outlet standing free always has a way to pay at it, and the card does not
jump its layout twice a minute as the code comes and goes.

**It is touched, not clicked.** Everything on this screen is sized in vmin,
which is right for something read from three metres away and wrong for
something poked with a finger: on an 800x480 panel a vmin is under five pixels,
and the cancel button came out seventeen pixels high with eight-pixel type.
Every control now has a floor in real pixels - 44 px for a button, 48 px and
17 px type for a field, which is also the size below which a browser zooms in
when a field is tapped. Where a card gets short the text and the spacing give
way; the controls do not.

**Out of contact it stops claiming things.** Measured by killing the station
with the page open: after about thirteen seconds the heading says so, the cards
dim and the status word becomes "not known" - "free" is a promise that somebody
can walk up and plug in, and a screen that has not been told anything for half
a minute cannot make it. The payment codes go at once rather than when the
banner appears, because a code carries about thirty seconds of life and a dead
one is worse than none: somebody scans it, pays nothing, and concludes the
station is broken. Starting the station again brings all of it back on its own,
with nobody touching the screen.

How much life a code has left is worked out from the difference between two of
the station's own timestamps, never by comparing one of them with this
machine's clock. A screen bolted to a wall has whatever clock somebody left in
it. Tested with that clock seven minutes out: no effect. A clock that *jumps* -
an NTP correction - costs one poll cycle, after which it is consistent again.

**Every question has a deadline, and only one is asked at a time.** A station
that is *down* rejects the connection and the page above notices. A station
that is *wedged* - alive enough to accept the connection, not alive enough to
answer - does neither, and `fetch` has no deadline of its own. Measured against
one wedged on purpose: twenty-six requests outstanding after a minute, growing
by one every two seconds, no warning anywhere on the screen, and an outlet
still drawn as free while a car was charging on it. Nothing had failed, so
nothing had been caught, so the page went on believing what it last heard -
with the clock ticking away in the corner, which is what made it look healthy.
A display that lies about a free bay is worse than a dark one.

Each request is now given four seconds, which is well under the thirteen it
takes for the screen to say it is out of contact, and only one is in flight at a
time. The same wedged station: ten requests over a minute, nine given up on, one
outstanding, the warning where it belongs - and when the station answered again
the screen caught up within five seconds without anybody touching it. The
one-at-a-time rule matters for that last part: a browser holds only a handful of
connections to one host, and a station that comes back should not find a queue
of stale questions in front of the only one that matters.

**A card is sent once.** Pressing the button used to change nothing on screen,
so people did what everybody does with a screen that does not react - pressed it
again. Three taps, three cards, and in the station's own log: started, stopped
after one second, started again. An even number of taps and somebody walks away
from an outlet that is not charging. The button now says "one moment" and both
buttons go inactive until the answer arrives, or until ten seconds have passed,
after which it says the station did not answer *in the language the screen is
in* and keeps the typed card number so nobody has to enter it twice. Measured
the same way: three taps, one card, one session.


## The local app

A third server, for an app on a phone in the station's own network - an open
WLAN, say - to start and stop a charge the way a card at a reader does. A
station has none unless it is given a port (`LocalAppPort`). The program gives
it one: `http://127.0.0.1:2350/` by default, `--local-app-port <n>` for another,
`--no-local-app` to leave it out, and `--local-app-any` to listen on every
address. That switch is its own. `--any` does not reach this server, and this
one does not move the web interface or the display: the network anybody may join
is the one place the administration must never be, so the app server goes there
only when somebody says so, and alone.

    POST /localStart                  {"evse": 1, "uid": "04 A2 B3 C4"}
    200  {"sessionId":"e969d12f3f0be40e51956d7a37c5bac9","evse":1,"uid":"04A2B3C4","started":true}

    POST /localStop/e969d12f3f0be40e51956d7a37c5bac9
    200  {"sessionId":"e969d12f3f0be40e51956d7a37c5bac9","evse":1,"seconds":0.0,"stopped":true}

A start is a card held up without the card. The UID is read by the rules a
reader's is - separators out, upper case, four to twenty bytes of hex - an outlet
out of service turns it away, a reservation lets in the card it is held for and
nobody else, and, as for a card, nobody authorises the UID itself. `"evse"` may
be left out where the station has one outlet. What differs is the end: an
occupied outlet is refused rather than stopped, and the answer carries a handle -
128 random bits - that is the app's one way of stopping what it started. The same
card at a reader still stops it, because it is the same card. The handle is in no
log line, not even the one for the request whose path carries it, and a handle
that stops nothing is answered the same whether it never was one or its session
has ended.

A refusal says why in `{"error": "..."}`, and its status says what kind:

| | |
|---|---|
| 400 | not a start at all: no UID, a UID that is none, an EVSE the station does not have, or none named where it has two |
| 404 | a handle that stops nothing |
| 409 | an outlet that is charging, held for somebody else or out of service |
| 501 | a start that carries a one-time password (`"totp"`) or a certificate (`"certificate"`) |

The last is refused rather than ignored. This station checks neither yet - nor a
challenge and a response - and a start that took one along unchecked would let
the app go on believing it had been checked. Until they are here, a UID is all it
takes, and on an open WLAN anybody in range can send any UID. That is what this
server is today, and why the library has none unless asked and the program keeps
it on the loopback address unless told.

The WebSocket at `ws://<host>:2350/localApp` takes the same two as messages, and
answers each with what the POST would have answered: its status in front, and
the message's `"id"` back where it had one. Asked of the program:

    → {"id": 1, "action": "start", "evse": 1, "uid": "04A2B3C4"}
    ← {"id":1,"action":"start","status":200,"sessionId":"<handle>","evse":1,"uid":"04A2B3C4","started":true}
    → {"id": 2, "action": "start", "evse": 1, "uid": "11223344"}
    ← {"id":2,"action":"start","status":409,"error":"EVSE 1 is already charging."}
    → {"id": 3, "action": "stop", "sessionId": "<handle>"}
    ← {"id":3,"action":"stop","status":200,"sessionId":"<handle>","evse":1,"seconds":0.0,"stopped":true}

One piece of code is behind both doors, so what one of them started the other
stops. And the card at the reader and the payment at the screen take an outlet
the way the app does - only where nothing is - so two starts at the same moment
are never both told that they started. They used to look first and write over
whatever was there after: with an app racing a card five thousand times, both
were told so in a fifth to more than a quarter of the rounds, and with an app
racing a payment, whose password takes a while to check, in more than nine out
of ten. `LocalAppTests` races them that way, and none is lost now. A station
that is told to stop says goodbye to every app on the WebSocket with a close
frame - 1001, going away - before its server goes. And nothing else is on this
port: no page, no sign-in, none of the administration and none of the display.
Everything else is a JSON 404 that lists what there is.


## The clock

`ChargingStation` takes a `TimeProvider` as its last constructor parameter and
hands it to everything of its own that asks what time it is: the timestamp of
every log entry, `CreatedAt`, the uptime the status resource reports, the
clock check and what the display says about the time, and the two stores
beside the configuration file. The system clock by default; an NTS-disciplined
or a fake one where a test or a calibration says so.

It is assigned first - by the node below, before the event log is built -
because the log stamps its entries with it: a clock set afterwards would leave
the log reading the system one, which is a log that cannot be held against
anything.

```csharp
sealed class FixedClock(DateTimeOffset Start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = Start;
    public override DateTimeOffset GetUtcNow() => Now;
}

var clock   = new FixedClock(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
var station = new ChargingStation(TimeProvider: clock);

clock.Now   = clock.Now.AddHours(13);
var entry   = station.Log.Info("Thirteen hours on.", "test");   // entry.Timestamp: 2000-01-01T13:00:00Z
var shown   = station.ClockJSON()["now"];                       // what the display shows: the same
```


## The log

Every entry carries a timestamp, a level (`debug`, `info`, `notice`,
`warning`, `error`, `critical`) and any number of tags (`http`, `ocpp`,
`15118`, `web`, `auth`, ...). The Logs page filters on both - the level counts
as a tag, so `critical` and `ocpp` can be picked together. The log is the
node's, and so are its three listeners below; the entries about the station
itself are tagged `station`, and a day's file is `station-2026-09-25.log`.

Anything in the station can write to it:

```csharp
station.Log.Warning("The CSMS did not answer the BootNotification.", "ocpp");
```

What the libraries below write through Illias' `DebugX` lands there too,
tagged `trace` plus whatever `TraceBridge` recognises in the text. That works
in a debug build only: `Debug.WriteLine` carries `[Conditional("DEBUG")]`, so
a release build of those libraries compiles the calls away. `--no-trace`
switches the bridge off.

Three places keep it, because they answer different questions. The console
shows it to whoever started the station, at the level they chose; the Logs
page keeps the last two thousand entries; and a `LogPath` handed to the
constructor writes every entry, down to the debug ones, into one file per UTC
day below it. The program above does that unless told `--no-log-file`, since
the other two are gone with the process. A file that cannot be written is said
once on stderr, and the file says how many entries it missed once it can be
written again.

The Logs page follows the log on `/api/v1/events`, and that stream asks, before
every entry it sends and at every heartbeat, whether whoever opened it would
still be let in. Once the session it was opened with has ended - signed out,
expired, or taken back with the account's others - the stream ends too, without
the entry, and the browser's next try is answered with a 401. One opened with
an API key ends the same way once the key is revoked or has run out, and one
opened with Basic auth once its password has changed.

A program that reads commands on the same console hands the log a way to write
around the line being typed, so that an entry arriving mid-word neither lands
inside the command nor waits for it:

```csharp
station.ShareConsoleWith(cli.WriteBlock);   // line off, entry whole, line back
```



## The OCPP log

The *OCPP log* page (`/ocpp-log`) shows every OCPP message this charging station sent and
received, over every connection it has: the ones it opened and the ones that
were opened to it, over a WebSocket or over SSH, in OCPP 2.1 and in OCPP 1.6.
A message it only passes on is there twice, as it went over the wire: in from
the node that sent it, and out to the one it went on to - and the answer the
same way back.

A line is one message: the time, which way it went, the node at the other end,
what kind of message it is (`CALL`, `RESULT`, `ERROR`, `RESULT ERROR`, `SEND`),
the action and the JSON array itself. An answer carries no action of its own,
only the id of its request, so it is shown with the action of the request it
answers - which the charging station remembers until the answer comes, apart for each node
at the other end and each direction, since both ends number their requests and
a node that passes a request on asks under an id of its own. Where it never saw
that request the action is a `?`. The node at the other end is the one the
connection was signed in as, or - for a connection of the charging station's own that names
none - the description it was written down with. A click on a line unfolds the
array laid out, with a button that copies it as it went over the wire. The page
follows along live, and filters by what a message says, by direction, by node
and by errors alone, over what is already in the browser.

A message that went over the wire as CBOR - over `ocpp2.1cbor` or
`ocpp1.6cbor` - is shown as the JSON it stands for, and marked `CBOR`: the CBOR
edge turns what comes in into that JSON before the OCPP adapter takes it, and
what goes out is that JSON before it is turned into CBOR. Not shown is CBOR that
stands for no OCPP message at all, which the edge refuses before anything else
sees it, and a message of the binary format of the BinaryDataStreams extension.
A message that was never sent - no connection to go over, or one it could not
be written to - is not shown either: this is what went over the wire.

It is kept in memory and nowhere else: the last 2000 messages, the oldest
falling out as new ones come. It is not written to a file, a restart starts it
empty, and *Clear view* clears only what the page shows. This is a different
thing from the event log above, whose files keep every entry and whose last
2000 entries are only what the Logs page shows: an OCPP message carries
identification tokens, card numbers and meter readings - who charged, where and
how much - which is why the event log takes them in only for a window somebody
opened (`webSocketServer.logging.payloads`), and why this log is written nowhere.

For the same reason it is for whoever may change the station server -
`connections:edit` - which is what opening that window asks for: the page shows
nobody what they could not have switched into the event log themselves. The
menu offers it to them alone, and the node asks again on every request and,
for the live stream, before every message.

The JSON API has it as the event log is had - a snapshot, then the stream from
where it ends:

- `GET /api/v1/ocpp/messages?limit=&after=&peer=` - the newest `limit` messages
  (500 unless asked, at most 2000), oldest first; only those after the id
  `after`, and only those of one node at the other end with `peer`. With them
  `lastId`, `count`, `capacity` and every node seen in `peers`.
- `GET /api/v1/ocpp/messages/events` - Server-Sent Events, one `message` event
  per message.

A message is
`{ id, timestamp, direction, kind, ocppVersion, peer, messageId, action, message, encoding }`,
`direction` being `in` or `out`, `kind` one of `request`, `response`,
`requestError`, `responseError` and `send`, and `encoding` `json` or `cbor`.

## Your participation

This software is Open Source under the **Affero GPL 3.0 license**.
We appreciate your participation in this ongoing project, and your help to
improve it and the e-mobility ICT in general. If you find bugs, want to
request a feature or send us a pull request, feel free to use the normal
GitHub features to do so. For this please read the Contributor License
Agreement carefully and send us a signed copy or use a similar free and
open license.
