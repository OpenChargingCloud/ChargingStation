# Working on ChargingStation

One EV charging station in C# on .NET 11: its EVSEs, sessions, meters and
display, the OCPP nodes that connect it to its back ends, and a web interface in
TypeScript. It is a library. The program that starts it is
[ChargingStationCLI](https://github.com/OpenChargingCloud/ChargingStationCLI).
Use English for code, comments, documentation and commit messages.

## Find the right file

[README.md](README.md) describes the whole station, its configuration included.
It is long: search it for the section you need.

| Area | Where |
|---|---|
| The station, one file per subject | `ChargingStation/ChargingStation.*.cs` |
| The sections of the configuration file | `ChargingStation/Configuration/`, `EVSEs/`, `RFID/` |
| What the Configuration pages read and write | `ChargingStation.Configuration.cs` |
| The JSON API, the display's and the local app's | `ChargingStation/HTTPAPI/` |
| Which role may do what | `ChargingStation/Web/StationAccess.cs` |
| What is refused over OCPP, and why | `ChargingStation.NotSupported.cs` |
| Meters and signed sessions | `ChargingStation/Meters/`, `ChargingStation.Meter*.cs`, `ChargingStation.SignedSessions.cs` |
| The wire below the charging cable | `ChargingStation/ISO15118/` |
| Commands at the command line | `ChargingStation/CommandLine/` |
| The station's own pages and its display | `ChargingStation/Frontend/src/` |

Much of what you see on a page is not here:

- Accounts, certificates, DNS, time, the log and their pages are
  [WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node)'s, imported as
  `@node/...` in the frontend.
- The connections to a CSMS, their pages, and the Device Model of DNS, NTS and
  SSH are `WWCP_OCPP_Node`'s in
  [WWCP_OCPP](https://github.com/OpenChargingCloud/WWCP_OCPP), imported as
  `@ocpp/...`.

What a local controller needs as well belongs there. Do not copy it into the
station.

## Rules to keep

- **The station answers what it does.** A back end that is told `Accepted`
  relies on it. The OCPP nodes below accept more than a station can do, so what
  is not implemented stands in `ChargingStation.NotSupported.cs`. Take it off
  that list when you implement it, and not before.
- **Both OCPP versions.** A change for OCPP 2.1 has a counterpart in OCPP 1.6,
  or a reason why not.
- **Changing EVSEs builds the OCPP nodes anew**, and hangs up every connection.
  What can be told to living nodes, such as availability, is told to them.
- **A meter value that was not measured is not reported as measured.** Without a
  meter the display's power is simulated, and says so.
- **Every host name is resolved by the node's own DNS client.** Hand it to every
  client you create.
- **The display and the local app server have ports of their own**, with no
  sign-in. They serve nothing of the administration.
- **A new resource of the API** goes into `StationAccess.cs`, with its roles, and
  into the type `Resource` in `Frontend/src/api/client.ts`. A test compares the
  two.
- **A configuration file is somebody's station.** Read what is there already, and
  keep what a change does not mention.
- Keys, passwords and one-time passwords never go into a log or an answer.

## Build and test

This repository does not build alone. Its projects reference Hermod, Norn, Styx,
WWCP_Core, WWCP_ISO15118, WWCP_Node and WWCP_OCPP as sibling directories. Use a
checkout of ChargingStationCLI with its submodules, where this one is
`libs/ChargingStation`, and run everything from its root. Its `AGENTS.md` says
what else is needed, the ISO 15118 schemas among it.

```sh
dotnet build ChargingStationCLI.slnx --configuration Release
dotnet test libs/ChargingStation/ChargingStationTests/ChargingStationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~ChangeAvailabilityTests"
```

- The build runs `npm ci` and webpack when they are due.
  `-p:SkipFrontendBuild=true` leaves them out.
- The whole suite takes a good while. Run the classes your change touches first,
  and everything before you hand over.
- The tests start real stations on real ports. Take ports from `TestPorts`, and
  make stations with `TestStations`. Wait for a state, not for a time.
- On a busy machine a test can fail for that alone. Run it again by itself
  before you call it a bug, and before you call it none.

For the frontend, in `ChargingStation/Frontend`:

```sh
npm run typecheck
npm run typecheck:test
npm test
```

`npm test` runs the tests of WWCP_OCPP_Node's pages too. There is no CI in this
repository: ChargingStationCLI runs all of it for the commits it pins.

## Style

Follow the code around you: framework type names (`String`, `UInt16`,
`Boolean`), parameters in PascalCase, aligned columns, `#region` blocks and XML
documentation. New files start with the AGPL header of the existing ones. A
comment says why, not what. In a text, put no "a" or "an" before a name you
interpolate; a test looks for it.

## Prepare the change

- Add a test that fails without the change, and see it fail.
- Bring [README.md](README.md) along: the section of the feature, and the table
  of the tests for a new test class.
- A change of WWCP_Node or WWCP_OCPP is committed there first. Say in the commit
  message here which commit it needs.
- State which checks you ran and which you left out.
