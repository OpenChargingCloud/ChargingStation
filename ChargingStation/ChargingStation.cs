/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Norn.NTS;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.EVSEs;
using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Transactions;
using cloud.charging.open.ChargingStation.Tickets;
using cloud.charging.open.ChargingStation.RFID;
using cloud.charging.open.ChargingStation.ISO15118;
using cloud.charging.open.protocols.OCPP.Node;

using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.ChargingStation.Web;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

using cloud.charging.open.protocols.WWCP.Node.KeyPins;

using cloud.charging.open.protocols.WWCP.Node.Certificates;

using WebSocketServerConfiguration = cloud.charging.open.protocols.OCPP.Node.Serving.WebSocketServerConfiguration;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// One charging station: the OCPP nodes it speaks through, the HTTP server
    /// in front of them, the JSON API at "/api" and the web interface at "/".
    /// </summary>
    /// <remarks>
    /// The web interface is a bundle of HTML, CSS and JavaScript built by
    /// webpack from Frontend/ and embedded into this assembly, so that the
    /// station is one file to deploy and needs nothing installed beside it. The
    /// browser and the station talk over the JSON API and one Server-Sent
    /// Events stream; nothing is rendered on the server.
    ///
    /// What every one of these programs is before it is anything in
    /// particular - the log, the configuration file, name resolution and the
    /// time, the certificate store, the accounts, and the HTTP server with the
    /// web interface behind it - is the <see cref="WWCPNode"/> below. A
    /// charging station is one of those with sections of its own in the same
    /// file, its own JSON API below "/api", a display on a port of its own,
    /// and the OCPP nodes it connects to its back ends with.
    /// </remarks>
    public partial class ChargingStation : OCPPServingNode
    {

        #region Data

        /// <summary>
        /// The manifest resource prefix of the embedded frontend bundle
        /// (see the EmbedFrontend target of ChargingStation.csproj).
        /// </summary>
        public const String  HTTPRoot            = "cloud.charging.open.ChargingStation.HTTPRoot.";

        /// <summary>
        /// The TCP port the web interface listens on, unless another is given.
        /// </summary>
        /// <remarks>
        /// The node below has a port of its own for a node of no particular
        /// kind, and this one is handed to it rather than left to it.
        /// </remarks>
        public static new readonly IPPort DefaultHTTPPort = IPPort.Parse(2348);

        /// <summary>
        /// The TCP port the display listens on, when nobody says otherwise.
        /// </summary>
        /// <remarks>
        /// Next to the web interface so that the pair is easy to remember, and
        /// a different socket so that the two can be bound to different
        /// addresses and firewalled apart - which is the whole reason the
        /// display is a second server. See
        /// <see cref="KioskHTTPAPI"/>.
        /// </remarks>
        public static readonly IPPort DefaultKioskPort = IPPort.Parse(2349);

        /// <summary>
        /// What the display's port is for, as a port that cannot be had names
        /// it: the other of the two things this station listens for, beside
        /// <see cref="NodePort.WebInterface"/>.
        /// </summary>
        public static readonly NodePort DisplayPort = new ("The display");

        /// <summary>
        /// How long a port the display moved away from still answers by default.
        /// </summary>
        public static readonly TimeSpan DefaultDisplayHandover = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The TCP port the program gives the local app server.
        /// </summary>
        /// <remarks>
        /// Next to the other two. A station built without a port for it has no
        /// local app server at all - this is the program's choice, not the
        /// station's default. See <see cref="LocalAppHTTPAPI"/>.
        /// </remarks>
        public static readonly IPPort DefaultLocalAppPort = IPPort.Parse(2350);

        /// <summary>
        /// What the local app server's port is for, as a port that cannot be
        /// had names it: the third thing this station may listen for.
        /// </summary>
        public static readonly NodePort AppPort = new ("The local app server");

        /// <summary>
        /// The organization the accounts of this station are in.
        /// </summary>
        /// <remarks>
        /// A charging station has no organizations to speak of, and this one
        /// exists because the HTTPExt API's sign-in refuses an account that is
        /// in none - "You do not have access to any organization!" - however
        /// right its password is. So there is exactly one, named after the
        /// thing it stands for.
        /// </remarks>
        public const String  DefaultOrganization          = "ChargingStation";

        /// <summary>
        /// What a charging station is to the node below it: what it calls
        /// itself in everything it says, the tag of its own entries, its
        /// product, the one organization of its accounts and what its log
        /// files are called. Known before one is made, for what -h shows.
        /// </summary>
        /// <remarks>
        /// Every name as it was before there was a node below: the entries
        /// about the station itself are tagged "station", the Server header
        /// says "OpenChargingCloud ChargingStation", and a day's log file is
        /// "station-2026-09-25.log" - so that a log directory kept since then
        /// goes on under the same names, and nothing reading one has to learn a
        /// second. The organization is written into the accounts at the first
        /// start and read back at every start after it, and must never change
        /// at all.
        /// </remarks>
        public static readonly NodeKind  ChargingStationKind  = new (
                                                                    Name:           "charging station",
                                                                    Tag:            "station",
                                                                    Product:        "ChargingStation",
                                                                    Organization:   DefaultOrganization,
                                                                    LogFilePrefix:  "station"
                                                                ) { Noun = "station" };

        /// <summary>
        /// Who is charging where, as far as the display is concerned. See
        /// ChargingStation.Kiosk.cs for what drives this and what does not.
        /// </summary>
        private readonly  ConcurrentDictionary<Byte, ChargingSession>  sessions = [];

        /// <summary>
        /// The display's server: replaced when the display is moved to another
        /// port - see ChargingStation.Display.cs.
        /// </summary>
        private           HTTPServer?                          kioskServer;

        /// <summary>
        /// Where the display listens, or null where there is no display.
        /// </summary>
        private readonly  IPAddress?                          kioskAddress;

        /// <summary>
        /// The port the command line gave the display, which a start puts it
        /// on whatever the file says.
        /// </summary>
        private readonly  IPPort?                              kioskPortGivenAtStart;

        /// <summary>
        /// Displays moved away from, still answering for a while to the screens
        /// pointed at them - see ChargingStation.Display.cs.
        /// </summary>
        private readonly  List<HTTPServer>                     handedOver = [];

        /// <summary>
        /// Every server of the display this station built and has not let go
        /// of: the display's, those moved away from that still answer, and
        /// one opened for a move not yet decided. What is still here when the
        /// station is let go of goes with it - see ChargingStation.Display.cs.
        /// </summary>
        private readonly  List<HTTPServer>                     displayServers = [];

        private readonly  HTTPServer?                          localAppServer;

        private readonly  WebPaymentsConfiguration?            webPayments;

        private           OCPPv1_6.   TestChargePointNode      cs01;
        private           OCPPv2_1.CS.TestChargingStationNode  cs02;

        // The OCPP nodes a change of the EVSEs replaced: stopped with the two
        // above when this station is let go of - see StopTheOCPPNodes.
        private readonly  List<AWWCPNetworkingNode>            replacedNodes = [];

        // What OCPP 2.1 and 1.6 read and change of the name servers and the
        // time servers, the roots for them a CSMS installs, lists and deletes,
        // and the security events of both - handed every node built for this
        // station, see BuildOCPPNodes.
        private readonly  DeviceModelBridge                    deviceModelBridge;

        // What each OCPP node keeps for the CSMS while it is out of reach, and
        // the monitors the CSMS set - one of each for the station, handed to
        // every node built for it, so that a node built anew keeps them.
        private readonly  protocols.WWCP.NetworkingNode.MessageQueue ocppQueue16;
        private readonly  protocols.WWCP.NetworkingNode.MessageQueue ocppQueue21;
        private readonly  OCPPv2_1.VariableMonitors            ocppMonitors = new();

        /// <summary>
        /// The directory beside the configuration file the OCPP nodes keep
        /// their queues for the CSMS in.
        /// </summary>
        public const String OCPPQueueDirectoryName = "ocpp-queue";

        /// <summary>
        /// The most a file an UpdateFirmware points the station to may have,
        /// 256 MiB: a firmware image of a station, with room to spare, and not
        /// so much that a wrong URL fills its disk. "maxDownloadSize" of its
        /// configuration file goes before it.
        /// </summary>
        public const Int64  MaxDownloadSize        = 256L * 1024 * 1024;

        #endregion

        #region Properties

        /// <summary>
        /// The EVSEs this station has, right now.
        /// </summary>
        /// <remarks>
        /// Changing this list rebuilds the OCPP nodes, so what it says and what
        /// a back end is told about this station are never two different things.
        /// </remarks>
        public IReadOnlyList<EVSEConfig>  EVSEs              { get; private set; }

        /// <summary>
        /// The most this station may draw from the grid in total, or null when
        /// nobody has said.
        /// </summary>
        /// <remarks>
        /// A property of the building rather than of the station: it is what
        /// the connection behind the meter allows, and it stays put while EVSEs
        /// are added and taken away in front of it. Nothing here enforces it
        /// yet - there is no load management in this station to enforce it
        /// with - so it is a number this station knows and reports, and the day
        /// smart charging arrives it is the number it starts from.
        /// </remarks>
        public Decimal?               UplinkPowerLimit_kW    { get; private set; }

        /// <summary>
        /// The quiet hours the screen on the front of this station keeps.
        /// </summary>
        /// <remarks>
        /// Never null, so that nothing has to ask twice whether this station has
        /// a display section before asking what it says: a station nobody has
        /// told simply has no quiet hours, which is the honest default - a
        /// screen that went dark on its own would be read as a fault.
        /// </remarks>
        public DisplayConfiguration   Display                { get; private set; }

        /// <summary>
        /// The calibration certificates this station runs under.
        /// </summary>
        public IReadOnlyList<CalibrationCertificate>  CalibrationCertificates  { get; private set; }

        /// <summary>
        /// The RFID readers this station has, and where they sit.
        /// </summary>
        public IReadOnlyList<RFIDReaderConfig>  RFIDReaders  { get; private set; }

        /// <summary>
        /// Whose charging station this is, and whose cards it recognises.
        /// </summary>
        public OperatorConfiguration          Operator               { get; private set; }

        /// <summary>
        /// What this charging station tells a CSMS it is: its nameplate.
        /// </summary>
        public NameplateConfiguration         Nameplate              { get; private set; }

        /// <summary>
        /// The identification whoever made this station gave it, which holds
        /// where its configuration file names none.
        /// </summary>
        private readonly OCPPv2_1.ChargingStation_Id?  idWhenMade;

        /// <summary>
        /// The identification of this charging station, where it has one: what
        /// its configuration file says ("nameplate.id"), or else what it was
        /// made with.
        /// </summary>
        /// <remarks>
        /// Both of its OCPP nodes are named by it. A station without one has
        /// the nodes 'test01' (OCPP 1.6) and 'test02' (OCPP 2.1), as every
        /// station had before there was one. Whom it says it is to a back end
        /// is a matter of each connection: the last part of the address connected to.
        /// </remarks>
        public OCPPv2_1.ChargingStation_Id?   Id
            => Nameplate.Id ?? idWhenMade;

        /// <summary>
        /// Whether a QR code to pay by is shown on the display.
        /// </summary>
        /// <remarks>
        /// Read from the file at the start and not changeable while running -
        /// see <see cref="WebPaymentsConfiguration"/>, which explains why the
        /// one setting in this station that carries a secret is the one setting
        /// that never travels over HTTP.
        /// </remarks>
        public Boolean                        WebPaymentsEnabled     { get; }

        /// <summary>
        /// Where the display of this station is, or null when it has none.
        /// </summary>
        public URL?                           KioskURL               { get; private set; }

        /// <summary>
        /// The port the display listens on, or null where there is no display.
        /// </summary>
        public IPPort?                        KioskPort              { get; private set; }

        /// <summary>
        /// The display API, on its own server and its own port.
        /// </summary>
        public KioskHTTPAPI?                  KioskAPI               { get; private set; }

        /// <summary>
        /// How long a port the display moved away from still answers, to tell
        /// the screens pointed at it where it went.
        /// </summary>
        /// <remarks>
        /// A screen asks every two seconds and goes where it is told at the
        /// first answer that says so, so a few seconds would do for a screen
        /// that is working. The rest is for one that is not, for the moment.
        /// </remarks>
        public TimeSpan                       DisplayHandover        { get; set; } = DefaultDisplayHandover;

        /// <summary>
        /// Where the local app server of this station is, or null when it has
        /// none - which it has not, unless it was given a port.
        /// </summary>
        public URL?                           LocalAppURL            { get; }

        /// <summary>
        /// The port the local app server listens on, or null where there is
        /// none.
        /// </summary>
        public IPPort?                        LocalAppPort           { get; }

        /// <summary>
        /// The local app API, on its own server and its own port.
        /// </summary>
        public LocalAppHTTPAPI?               LocalAppAPI            { get; }

        /// <summary>
        /// The JSON API at "/api/".
        /// </summary>
        public CSHTTPAPI                      API                    { get; }

        /// <summary>
        /// What this station was given for the wire below the cable when it was
        /// made - by the command line: the first EVSE's link, and the
        /// certificate every link shows.
        /// </summary>
        /// <remarks>
        /// What each link offers is <see cref="V2GOptionsOf"/>, which lays the
        /// file's "v2g" section over this; the links that are up are
        /// <see cref="V2GLinks"/>.
        /// </remarks>
        public V2GOptions                     V2GOptions             { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create a charging station with a web interface in front of it.
        /// Nothing listens yet: <see cref="WWCPNode.Start"/> does.
        /// </summary>
        /// <param name="DNSClient">The DNS client used by everything below.</param>
        /// <param name="NTSClient">The time client.</param>
        /// <param name="HTTPServer">An HTTP server to register within, or null to make one.</param>
        /// <param name="BasePath">What everything of this station sits below; the root by default. Something else only where several of these programs share one HTTP server.</param>
        /// <param name="HTTPRootPath">The root path of the JSON API, "/api" below <paramref name="BasePath"/> by default.</param>
        /// <param name="ExtAPI">An HTTPExt API to sign in against, or null for one of this station's own. Handing one in is what makes one sign-in open several of these programs at once.</param>
        /// <param name="HTTPHostname">The address to listen on; the loopback address by default.</param>
        /// <param name="HTTPPort">The TCP port to listen on; <see cref="DefaultHTTPPort"/> by default.</param>
        /// <param name="AccountsPath">The directory the accounts live in between starts.</param>
        /// <param name="ConfigFile">Where everything this station can be told in writing lives: one file, whose sections the node below and the station each read for themselves; "configuration.json" beside the process by default.</param>
        /// <param name="EVSEs">What this station is made of, unless the configuration file says otherwise; one 22 kW type 2 socket by default.</param>
        /// <param name="UplinkPowerLimit_kW">The most this station may draw from the grid, unless the configuration file says otherwise; unknown by default.</param>
        /// <param name="CalibrationCertificates">The calibration certificates it runs under, unless the configuration file says otherwise; none by default.</param>
        /// <param name="KioskPort">The TCP port the display listens on; DefaultKioskPort by default. Its own server on its own port - see KioskHTTPAPI.</param>
        /// <param name="KioskHostname">The address the display listens on; the same as the web interface by default.</param>
        /// <param name="NoKiosk">Whether to leave the display out entirely, so that the station listens on one port.</param>
        /// <param name="LocalAppPort">The TCP port the local app server listens on, or null for no such server - which is the default. See LocalAppHTTPAPI.</param>
        /// <param name="LocalAppHostname">The address the local app server listens on; the loopback address by default, and never the web interface's or the display's by implication.</param>
        /// <param name="Frontend">Where the web interface comes from; the bundle embedded in this assembly by default.</param>
        /// <param name="CertificatesPath">The directory the certificate store lives in between starts; what the configuration file says, or "certificates" beside it, by default.</param>
        /// <param name="V2G">What to offer a vehicle on the wire below the charging cable; nothing by default.</param>
        /// <param name="Log">The event log; a new one by default.</param>
        /// <param name="LogToConsole">Whether the event log is also written to the console.</param>
        /// <param name="ConsoleLogLevel">What the console shows of it.</param>
        /// <param name="LogPath">The directory the log files are written to, or null to write none.</param>
        /// <param name="BridgeDebugLog">Whether what the libraries below write with DebugX ends up in the log.</param>
        /// <param name="TimeProvider">Where this station reads the time; the system clock by default.</param>
        /// <param name="SSH">What the program says about serving the command line over SSH; nothing by default - see SSHSettings.</param>
        /// <param name="Web">What the program says of HTTPS and of the reverse proxies in front - --https, --https-cert, --redirect-port and --trusted-proxy - over the "web" section of the configuration file; nothing by default, and then the file alone says it.</param>
        public ChargingStation(OCPPv2_1.ChargingStation_Id?          Id                        = null,
                               DNSClient?                            DNSClient                 = null,
                               NTSClient?                            NTSClient                 = null,
                               HTTPServer?                           HTTPServer                = null,
                               HTTPPath?                             BasePath                  = null,
                               HTTPPath?                             HTTPRootPath              = null,
                               HTTPExtAPI?                           ExtAPI                    = null,
                               IPAddress?                           HTTPHostname              = null,
                               IPPort?                               HTTPPort                  = null,
                               String?                               AccountsPath              = null,
                               WWCPConfigFile?                       ConfigFile                = null,
                               IEnumerable<EVSEConfig>?              EVSEs                     = null,
                               Decimal?                              UplinkPowerLimit_kW       = null,
                               IEnumerable<CalibrationCertificate>?  CalibrationCertificates   = null,
                               IPPort?                               KioskPort                 = null,
                               IPAddress?                           KioskHostname             = null,
                               Boolean                               NoKiosk                   = false,
                               IPPort?                               LocalAppPort              = null,
                               IPAddress?                           LocalAppHostname          = null,
                               IStaticContentSource?                 Frontend                  = null,
                               String?                               CertificatesPath          = null,
                               V2GOptions?                           V2G                       = null,
                               EventLog?                             Log                       = null,
                               Boolean                               LogToConsole              = true,
                               LogLevel                              ConsoleLogLevel           = LogLevel.Info,
                               String?                               LogPath                   = null,
                               Boolean                               BridgeDebugLog            = true,
                               TimeProvider?                         TimeProvider              = null,
                               SSHSettings?                          SSH                       = null,
                               WebConfiguration?                     Web                       = null)

            : base(Kind:                      ChargingStationKind,
                   Version:                   typeof(ChargingStation).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                   HTTPPort:                  HTTPPort ?? DefaultHTTPPort,
                   HTTPHostname:              HTTPHostname,
                   HTTPServer:                HTTPServer,
                   BasePath:                  BasePath,
                   HTTPRootPath:              HTTPRootPath,
                   ExtAPI:                    ExtAPI,
                   AccountsPath:              AccountsPath,
                   // What a charging station adds to what every node has - its
                   // resources, and the operator's and the installer's roles as
                   // data - so that a role means here what it means on every node,
                   // and the configuration file may add one. See StationAccess.
                   Resources:                 StationAccess.Resources,
                   RoleDefinitions:           StationAccess.Roles,
                   ConfigFile:                ConfigFile,
                   DNSClient:                 DNSClient,
                   NTSClient:                 NTSClient,
                   Frontend:                  Frontend ?? new EmbeddedContentSource(HTTPRoot, typeof(ChargingStation).Assembly),
                   CertificatesPath:          CertificatesPath,

                   // TLS's four, the identity the web interface shows over HTTPS,
                   // and the three roots a vehicle's certificates chain to, and
                   // none of what only a vehicle holds - its own
                   // certificate, its contracts, its OEM provisioning certificate,
                   // the key it checks a tariff with. The TLS roots are what a
                   // time server and a name server may be vouched for by, and
                   // their server certificates what one may be held to; the
                   // V2G, Mobility Operator and OEM roots are what Plug & Charge
                   // checks a vehicle against. The TLS identity is who the
                   // station is - to a meter, and to a back end it connects to.
                   CertificateKinds:          StoredCertificateKinds,

                   // Who the station is to a back end it connects to is made here:
                   // a key, a signing request, and the certificate that comes
                   // back for it - see ChargingStation.Certificates.cs. And
                   // who its own servers are, the web interface for one: a
                   // key made here need not be carried to the station.
                   CertificateRequestKinds:   [ CertificateKind.TLSIdentity, CertificateKind.TLSServerIdentity, StationKeyKind ],

                   // Beside "dns" and "nts": a TLS root may vouch for the meters
                   // of the EVSEs and for nothing else - see ChargingStation.Meters.cs.
                   //
                   // And "ocpp": a TLS root may vouch for the servers of the OCPP
                   // connections and for nothing else - see WWCPNode.ServerPins.cs.
                   CertificateUsages:         [ MeterCertificateUsage, OCPPCertificateUsage ],
                   Log:                       Log,
                   LogToConsole:              LogToConsole,
                   ConsoleLogLevel:           ConsoleLogLevel,
                   LogPath:                   LogPath,
                   BridgeDebugLog:            BridgeDebugLog,
                   TimeProvider:              TimeProvider,
                   SSH:                       SSH,

                   // HTTPS of the station's own, or the proxies in front
                   // believed: with --any the sign-in would otherwise cross the
                   // network in the clear - see the node's "web" section.
                   Web:                       Web)

        {

            // "this." throughout, and not for tidiness: the parameters of this
            // constructor shadow the properties of the same name, and a
            // parameter such as "Log" or "ConfigFile" is null whenever the
            // caller did not bring one of its own - the same trap that once
            // stopped this station from starting at all.

            this.V2GOptions  = V2G ?? V2GOptions.Off;

            #region The stores beside the configuration file

            this.Connections = new ConnectionStore(
                                   System.IO.Path.Combine(
                                       System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                                       ConnectionStore.DefaultDirectoryName
                                   ),
                                   this.TimeProvider,
                                   this.NodeNoun,
                                   OCPPConnecting.Rules
                               );

            // The key pins of its wss:// connections, decided by WWCP_OCPP_Node,
            // and what TLSClientController reads and writes of them - see
            // WWCPNode.KeyPins.cs and OCPPConnecting.TLSClient.cs.
            this.keyPinning       = NewKeyPinning();
            OCPPConnecting.MakeTLSClientSource();

            // The transactions told to the back end over OCPP, beside the
            // configuration - see ChargingStation.Transactions.cs.
            this.Transactions   = new TransactionStore(
                                      System.IO.Path.Combine(
                                          System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                                          TransactionStore.DefaultFileName
                                      ),
                                      unreadable => this.Log.Warning(unreadable, "ocpp", "transactions")
                                  );

            // Where a back end told copies of a transaction said something
            // else of its token than the owner, beside the configuration.
            this.TokenStatusDifferences = new TokenStatusDifferences(
                                              System.IO.Path.Combine(
                                                  System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                                                  TokenStatusDifferences.DefaultDirectoryName
                                              )
                                          );

            // What it holds of the EMSPs' charging tickets, beside the
            // configuration - see ChargingStation.Tickets.cs.
            this.Tickets        = new TicketStore(
                                      System.IO.Path.Combine(
                                          System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                                          TicketStore.DefaultFileName
                                      ),
                                      this.TimeProvider,
                                      unreadable => this.Log.Warning(unreadable, "tickets")
                                  );

            this.SignedSessions = new SignedSessionStore(
                                      System.IO.Path.Combine(
                                          System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                                          SignedSessionStore.DefaultDirectoryName
                                      ),
                                      unreadable => this.Log.Warning(unreadable, "meter", "sessions")
                                  );

            // A session the meter was told about before the station last
            // stopped, and was not done with: unsigned, unless its meter still
            // has it and hands over its document when the next session begins.
            foreach (var open in this.SignedSessions.Open)
                this.SignedSessions.Keep(open with {
                    State  = SignedSessionState.Unsigned,
                    Error  = $"The station stopped while this session was {open.State.ToString().ToLowerInvariant()} at its meter."
                });

            // Which identities exist is the certificate store's business and
            // changes while this one is alive, so it is asked rather than told
            // once.
            this.Connections.KnownCertificateIds  = () => this.Certificates.ByKind(CertificateKind.TLSIdentity).Select(entry => entry.Id);
            this.Connections.OnNotice            += (level, message) => this.Log.Log(level, message, "ocpp", "connections");

            // What a station of before kept in a directory of its own: its
            // keys and their certificates, into the certificate store - and
            // its connections with them. Once, and before anything connects.
            MoveClientKeysIntoTheStore(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".",
                    FormerClientKeysDirectoryName
                )
            );
            this.Connections.OnConnectionsChanged += () => OCPPConnecting.FollowSSHClientComponents(cs02);

            // Before the connecting below, which is told after it: a connection
            // connected again has its TLSClientController instance by then - see
            // OCPPConnecting.TLSClient.cs.
            this.Connections.OnConnectionsChanged += () => OCPPConnecting.FollowTLSClientComponents(cs02);

            // What is written down is what is connected to, from the moment it is
            // written - see WWCPNode.Peers.cs.
            this.Connections.OnConnectionsChanged += () => _ = ApplyConnectionChanges();

            // What each back end may do, by the rights of its peer: refused when
            // saved, the presets of OCPP written once, and held to them both ways
            // (Node-Connections-Concept.md, section 3.6).
            UsePeerRights();

            this.SshKey = new SshClientKey(
                              System.IO.Path.Combine(this.Connections.Path, SshClientKey.DirectoryName),
                              $"chargingstation@{Environment.MachineName}",
                              NodeNoun:  this.NodeNoun
                          );

            this.SshKey.OnNotice                 += (level, message) => this.Log.Log(level, message, "ocpp", "connections", "ssh", "security");

            // And the keys somebody made beside it, on the page of the client
            // identities: read now, so that a connection that names one is
            // checked against what is there from the first one written down.
            _ = this.SshKeys;

            #endregion

            #region What the configuration file says about a charging station

            // Its own sections of the document the node below has already
            // read: the ones that reading passed over are the ones this is
            // for. A file that is there but cannot be read has stopped the
            // node before this line; a section of it that is wrong stops the
            // station here, for the same reason - somebody wrote down what
            // their station is and got it wrong, and quietly running as
            // something else instead would be worse than stopping.
            if (!StationConfiguration.TryParse(ConfigurationDocument, out var configuration, out var problem))
                throw new InvalidOperationException($"'{this.ConfigFile.Path}': {problem} Repair or remove '{this.ConfigFile.Path}' and start again.");

            if (!configuration.IsEmpty)
                this.Log.Info($"Station configuration from '{this.ConfigFile.Path}': {configuration}.", "config");

            // The EVSEs used to live in a file of their own. Somebody who has
            // one of those and starts this station would otherwise find it
            // running on one imaginary socket and no explanation anywhere.
            if (configuration.EVSEs is null)
            {

                var formerEVSEFile = Path.Combine(Path.GetDirectoryName(this.ConfigFile.Path) ?? ".", "evses.json");

                if (File.Exists(formerEVSEFile))
                    this.Log.Warning(
                        $"'{formerEVSEFile}' is no longer read: the EVSEs now live in the \"evses\" section of " +
                        $"'{this.ConfigFile.Path}'. Move them over, or configure them again in the web interface.",
                        "evse", "config"
                    );

            }

            // Same rule for the wire below the cable as for everything else in
            // the file: the command line asked for something, and the file has
            // the last word on it. Nothing is started here - Start() does that,
            // much later - so this only decides what will be started.
            if (configuration.V2G is not null)
                this.v2gFile = configuration.V2G;

            // How each EVSE's meter is read; read from Start() on.
            if (configuration.Meters is not null)
                this.metersFile = configuration.Meters;

            #endregion

            #region The EVSEs this station has

            this.IsOperative = configuration.Availability?.Operative ?? true;

            this.EVSEs = configuration.EVSEs
                             ?? EVSEs?.OrderBy(evse => evse.Id).ToArray()
                             ?? [ EVSEConfig.Default(1) ];

            this.Log.Info(
                $"{this.EVSEs.Count} EVSE(s): {String.Join("; ", this.EVSEs)}.",
                "evse", "config"
            );

            if (!IsOperative)
                this.Log.Notice(
                    "This charging station is out of service as a whole: nobody can charge at any of its EVSEs.",
                    "evse", "config"
                );

            LogCustomConnectorTypes(this.EVSEs);

            #endregion

            #region What this station may draw, and what it is certified for

            this.UplinkPowerLimit_kW = configuration.Power?.UplinkPowerLimit_kW
                                           ?? UplinkPowerLimit_kW;

            LogPowerLimits();

            this.CalibrationCertificates = configuration.Calibration
                                               ?? CalibrationCertificates?.ToArray()
                                               ?? [];

            LogCalibrationCertificates(this.CalibrationCertificates);

            this.RFIDReaders = configuration.RFID ?? [];

            LogRFIDReaders(this.RFIDReaders);

            this.Operator       = configuration.Operator      ?? new OperatorConfiguration();
            this.Nameplate      = configuration.Nameplate     ?? new NameplateConfiguration();
            this.idWhenMade     = Id;

            // The logos the display shows, as files put up over SFTP.
            AddLogoAreas();

            this.WebPaymentsEnabled = configuration.WebPayments?.Enabled == true &&
                                      configuration.WebPayments.URLTemplate.HasValue;

            if (configuration.WebPayments?.Enabled == true && !configuration.WebPayments.URLTemplate.HasValue)
                this.Log.Warning(
                    $"Web payments are switched on in '{this.ConfigFile.Path}' but no 'urlTemplate' is configured; " +
                    "the display will show no QR code.",
                    "kiosk", "config"
                );

            this.webPayments  = configuration.WebPayments;
            this.Display      = configuration.Display ?? new DisplayConfiguration();

            // What the owner of a transaction is told while it runs - see
            // ChargingStation.MeterValues.cs.
            this.MeterValuesInterval_s  = configuration.MeterValues?.Interval_s ?? 0;
            this.MeterValuesMeasurands  = configuration.MeterValues?.Measurands ?? MeterValuesConfiguration.DefaultMeasurands;
            this.MeterPublicKeyWith     = configuration.MeterValues?.PublicKey  ?? MeterValuesConfiguration.DefaultPublicKey;

            // What the operator takes of an EMSP's charging tickets at the
            // most - see ChargingStation.Tickets.cs.
            this.TicketsConfiguration   = configuration.Tickets ?? new TicketsConfiguration();

            if (Display.DimsAtNight)
                this.Log.Info($"The display is {Display}.", "kiosk", "config");

            #endregion

            #region The JSON API

            this.Log.Info(
                OwnsExtAPI
                    ? $"The accounts of this station are in '{this.ExtAPI.DatabaseFileName}', its HTTPExt API at '{this.ExtAPI.RootPath}'."
                    : $"This station signs in against accounts it shares, at '{this.ExtAPI.RootPath}'.",
                "web", "http"
            );

            // The JSON API at "/api", beside the web interface the node below
            // has already put at "/". The more specific of the two, so that an
            // unknown /api path never reaches the single-page-application
            // stub.
            this.API           = new CSHTTPAPI(
                                     HTTPServer:  this.HTTPServer,
                                     Station:     this,
                                     ExtAPI:      this.ExtAPI,
                                     Log:         this.Log,
                                     APIPath:     this.HTTPRootPath,
                                     Version:     Version
                                 );

            #endregion

            #region The display, on a server and a port of its own

            // Its own listener rather than another page, so that the screen in
            // the car park and the administration of this station are two
            // sockets that can be bound to two addresses - see KioskHTTPAPI
            // for the whole argument. Building it here and starting it in
            // OnListening, once the node below has its own port.
            var webAddress      = HTTPHostname ?? IPv4Address.Localhost;
            var displayAddress  = (IPAddress?) null;

            if (!NoKiosk)
            {

                // The command line's port first, then the file's: a switch
                // given at a start is the more deliberate statement, and it is
                // the way back up when the port in the file is one something
                // else has taken.
                var address       = webAddress;
                var kioskAddress  = KioskHostname ?? address;
                var kioskPort     = KioskPort     ?? Display.Port ?? DefaultKioskPort;

                displayAddress    = kioskAddress;

                if (kioskAddress.Equals(address) && kioskPort == this.HTTPPort)
                    throw Refused(new ArgumentException(
                              $"The display and the web interface would both listen on {address}:{this.HTTPPort}. " +
                              "The point of the display being its own server is that it is somewhere else.",
                              nameof(KioskPort)
                          ));

                this.kioskAddress           = kioskAddress;
                this.kioskPortGivenAtStart  = KioskPort;

                (this.kioskServer, this.KioskAPI) = BuildTheDisplay(kioskAddress, kioskPort, SayWhatIsMissing: true);

                this.KioskPort    = kioskPort;
                this.KioskURL     = URL.Parse($"http://{kioskAddress}:{kioskPort}/");

            }

            #endregion

            #region The local app, on a server and a port of its own - when it is given one

            // A third listener for a third kind of visitor: an app on a phone in
            // the station's own network, which may be an open WLAN. None unless
            // a port is given, and on the loopback address unless an address is
            // given: it is the one of the three that faces a network nobody
            // controls, so it goes there only when somebody says so, never by
            // following the web interface or the display. See LocalAppHTTPAPI.
            if (LocalAppPort.HasValue)
            {

                var appAddress  = LocalAppHostname ?? IPv4Address.Localhost;
                var appPort     = LocalAppPort.Value;

                if (appAddress.Equals(webAddress) && appPort == this.HTTPPort)
                    throw Refused(new ArgumentException(
                              $"The local app server and the web interface would both listen on {appAddress}:{appPort}. " +
                              "The point of the local app server being its own server is that the administration is somewhere else.",
                              nameof(LocalAppPort)
                          ));

                if (displayAddress is not null && appAddress.Equals(displayAddress) && appPort == this.KioskPort)
                    throw Refused(new ArgumentException(
                              $"The local app server and the display would both listen on {appAddress}:{appPort}.",
                              nameof(LocalAppPort)
                          ));

                this.localAppServer  = new HTTPServer(
                                           IPAddress:       appAddress,
                                           TCPPort:         appPort,
                                           HTTPServerName:  $"OpenChargingCloud ChargingStation Local App v{Version}",
                                           DNSClient:       this.DNSClient
                                       );

                this.LocalAppPort    = appPort;
                this.LocalAppURL     = URL.Parse($"http://{appAddress}:{appPort}/");

                this.LocalAppAPI     = new LocalAppHTTPAPI(
                                           HTTPServer:  localAppServer,
                                           Station:     this,
                                           Log:         this.Log
                                       );

                // Without the handle a stop carries in its path: whoever can read
                // the log could otherwise end that session.
                localAppServer.OnHTTPRequest += (server, request, cancellationToken) => {
                    this.Log.Debug($"{request.HTTPMethod} {LocalAppHTTPAPI.Loggable(request.Path)} from {request.RemoteSocket}", "localapp", "http");
                    return Task.CompletedTask;
                };

            }

            #endregion

            #region The OCPP nodes

            // What OCPP shows of the name servers and the time servers is read
            // from this node at every read; which components there are for them
            // follows each change. Security events go to every version a
            // connection is configured for.
            deviceModelBridge   = new DeviceModelBridge(this,
                                                        CSMSNames,
                                                        ConnectsOCPP2_1: () => Connections.Connections.Any(connection => connection.OCPPVersion == OCPPVersion.OCPP2_1),
                                                        ConnectsOCPP1_6: () => Connections.Connections.Any(connection => connection.OCPPVersion == OCPPVersion.OCPP1_6));

            // What a GetLog and a GetDiagnostics upload: the station's own log,
            // to a file server of its configuration - over SFTP or HTTP(S).
            deviceModelBridge.FileTransfers.FileProvider    = NodeLogFiles.Provider(this);

            // What an UpdateFirmware downloads: at most MaxDownloadSize.
            deviceModelBridge.FileTransfers.MaxDownloadSize = MaxDownloadSize;

            // Security events and monitor events wait in a file beside the
            // configuration while the CSMS is out of reach.
            var queues          = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.ConfigFile.Path)) ?? ".", OCPPQueueDirectoryName);
            ocppQueue16         = new protocols.WWCP.NetworkingNode.MessageQueue(System.IO.Path.Combine(queues, "queue-1.6.jsonl"), Clock: this.TimeProvider);
            ocppQueue21         = new protocols.WWCP.NetworkingNode.MessageQueue(System.IO.Path.Combine(queues, "queue-2.1.jsonl"), Clock: this.TimeProvider);

            // Which keys sign as which role, the policy table and its mode: kept
            // beside the configuration, and given to both nodes - see
            // ChargingStation.Signatures.cs.
            LoadSignerRoles();

            // Built from the EVSEs above, and rebuilt whenever those change -
            // see BuildOCPPNodes, which is the one place that knows how an EVSE
            // of this station is spelled in each of the two protocols.
            (cs01, cs02) = BuildOCPPNodes(this.EVSEs);

            this.Log.Info($"OCPP 1.6 charge point '{cs01.Id}' and OCPP 2.1 charging station '{cs02.Id}' are set up with {this.EVSEs.Count} EVSE(s).", "ocpp");

            // What was running when the station last stopped is over: ended as
            // a power loss, and told, with any end that was not told then.
            EndTransactionsOfBefore();

            // The port a CSMS or a local controller connects to, where the station
            // cannot connect to them: after the nodes, because its servers are
            // attached to them, and listening from Start() on where the file
            // says so - see ChargingStation.Serving.cs. OCPP 1.6 on it as
            // well where the file names no subprotocols: the station is a node
            // of each, and the port hands a WebSocket by the subprotocol it
            // asks for to the one that speaks it. Not written to the file,
            // which goes on saying "the default decides".
            // And a tool commissioning this station over SSH, on the subsystem
            // of OCPP - see OCPPServingNode.Commissioning.cs. Served from
            // Start() on.
            BuildOCPPServer((configuration.OCPPServer ?? new WebSocketServerConfiguration()) with {
                                Subprotocols = configuration.OCPPServer?.Subprotocols ?? DefaultStationPortSubprotocols
                            },
                            configuration.Commissioning);

            #endregion

            #region The command line over SSH

            // The station's own, with its commands beside the node's, for every
            // program that hosts a station - not only for ChargingStationCLI.
            // A program may still set another before the station starts.
            CommandLines        = (terminal, caller) => new CommandLine.StationCLI(this, terminal, caller);

            #endregion

        }

        #endregion


        #region (protected override) OnListening()

        /// <summary>
        /// The display's port and the local app server's, once the web
        /// interface has its own.
        /// </summary>
        /// <remarks>
        /// Before this station calls itself started, so that a display or a
        /// local app server that cannot have its port ends the start rather
        /// than leaving a station that says it is listening and is missing a
        /// door. The socket layer throws the same exception for every server,
        /// and its own words for it name neither the port nor what the port was
        /// for; both are known here.
        ///
        /// The node below lets go of the web interface's port again on the way
        /// out, and knows nothing of the display's: when the local app server
        /// is the one that fails, the display is already listening, and it is
        /// this station's to stop. A station that did not start is not stopped
        /// by anybody - its Stop() returns at once.
        /// </remarks>
        protected override async Task OnListening()
        {

            // Each on the socket systemd handed over for its port, where it
            // handed one over - as the node below does with its own.
            if (kioskServer is not null && KioskPort.HasValue)
            {

                if (HandedOverSocketFor(KioskPort.Value, "The display") is Socket handedOver)
                    kioskServer.ListenOn(handedOver);

                try
                {
                    await kioskServer.Start();
                }
                catch (SocketException problem)
                {
                    throw new PortUnavailableException(KioskPort.Value, problem, DisplayPort);
                }
            }

            if (localAppServer is not null && LocalAppPort.HasValue)
            {

                if (HandedOverSocketFor(LocalAppPort.Value, "The local app server") is Socket handedOver)
                    localAppServer.ListenOn(handedOver);

                try
                {
                    await localAppServer.Start();
                }
                catch (SocketException problem)
                {

                    if (kioskServer is not null)
                        await kioskServer.Stop();

                    throw new PortUnavailableException(LocalAppPort.Value, problem, AppPort);

                }
            }

        }

        #endregion

        #region (protected override) OnStarted()

        /// <summary>
        /// What a station says and does once it is up: where its display and
        /// its API are, then the wire below the cable, then the back ends.
        /// </summary>
        protected override async Task OnStarted()
        {

            if (KioskURL.HasValue)
                Log.Notice($"The display is listening on {KioskURL.Value} - no sign-in, and nothing of the administration on it.", "kiosk", "http");

            if (LocalAppURL.HasValue)
                Log.Notice($"The local app server is listening on {LocalAppURL.Value} - no sign-in: a card's UID starts a charge, as at a reader, and nothing of the administration is on it.", "localapp", "http");

            Log.Info($"The JSON API is at {APIURL}v1/status", "web", "http");

            // So that the EVSEs page follows what an EVSE does - see
            // ChargingStation.EVSEStatus.cs.
            StartWatchingTheEVSEs();

            // The meters of the EVSEs, each read in a loop of its own - see
            // ChargingStation.Meters.cs. Nothing here waits for a meter.
            StartMeters();

            // After the web interface, so that whoever is watching the Logs
            // page sees SLAC, SDP and the V2G endpoint come up rather than
            // having to reload to find out how it went.
            await StartV2GLinks();

            // A tool speaking OCPP to this station over its SSH server, where
            // the file says so - see OCPPServingNode.Commissioning.cs.
            StartCommissioning();

            // A CSMS or a local controller connecting to this station, where the
            // file says so - see ChargingStation.Serving.cs. Before the
            // connections are made, so that what is said of a connection
            // the other end makes is that it is waited for. A port that is
            // taken is said and does not stop the station: it connects to what it
            // connects to all the same.
            try
            {
                await StartOCPPServer();
            }
            catch (Exception e)
            {
                Log.Critical($"The station port could not be started: {e.GetBaseException().Message}", "ocpp", "station");
            }

            // After the web interface for the same reason as the V2G link
            // above: somebody watching the Logs page sees each back end come up
            // or fail while it happens, rather than reloading afterwards to
            // find out how it went. Nothing in here throws - see
            // ConnectConfiguredConnections.
            await ConnectConfiguredConnections();

            // A certificate that runs out while a connection stands - see
            // OCPPServingNode.NameServerCertificates.cs of WWCP_OCPP_Node.
            StartLookingAtCertificates();

        }

        #endregion

        #region (protected override) OnStopping()

        /// <summary>
        /// End what this station holds open beyond the web interface, before
        /// the server stops.
        /// </summary>
        /// <remarks>
        /// Every step is taken, even where one before it failed, and what
        /// failed first is thrown on once all of them were. A stop that fails
        /// has stopped all the same and is not begun again - a second Stop()
        /// does nothing - so whatever a failed step kept this from doing would
        /// stay undone for as long as the process runs: the display's and the
        /// local app's ports bound, an app on the WebSocket never told. Each
        /// step that fails is logged with what it was, which the exception
        /// thrown on does not say.
        /// </remarks>
        protected override async Task OnStopping()
        {

            ExceptionDispatchInfo? failed = null;

            async Task Take(String Step, Func<Task> Doing)
            {
                try
                {
                    await Doing();
                }
                catch (Exception e)
                {
                    Log.Warning($"Stopping, {Step} failed: {e.Message}", Kind.Tag);
                    failed ??= ExceptionDispatchInfo.Capture(e);
                }
            }

            StopWatchingTheEVSEs();

            StopWatchingTicketLimits();

            StopLookingAtCertificates();

            await Take("ending commissioning over SSH", () => {
                StopCommissioning("the station is stopping");
                return Task.CompletedTask;
            });

            await Take("stopping the station port", StopOCPPServer);

            await Take("ending the V2G links", EndTheV2GLinks);

            await Take("letting go of the meters", EndTheMeters);

            // Before the servers, so that a close this station asked for is
            // recognised as one and does not start a reconnect on the way out.
            await Take("hanging up the OCPP connections", HangUp);

            // The event streams of the JSON API are not ended here: the node
            // ends them itself before it asks this, as for every kind of node.

            if (kioskServer is not null)
                await Take("stopping the display's server", () => kioskServer.Stop());

            // And the ports it moved away from, which are still telling a
            // screen where it went: on the way out there is nowhere left to go.
            // They are let go of for good, not only stopped, since a start
            // hands nothing over again.
            foreach (var old in TakeTheHandedOver())
                await Take("letting go of a port the display moved away from", () => LetGoOf(old));

            // Each app on the WebSocket told with a close frame that the station
            // is going, rather than left to find out from a broken connection -
            // then the server, which would close their sockets anyway.
            if (LocalAppAPI is not null)
                await Take("telling the apps on the WebSocket", LocalAppAPI.CloseWebSockets);

            if (localAppServer is not null)
                await Take("stopping the local app server", () => localAppServer.Stop());

            failed?.Throw();

        }

        #endregion

        #region DisposeAsync()

        /// <summary>
        /// Stop, stop the OCPP nodes, let go of the servers of the display and
        /// of the local app, and let go of what the node below holds.
        /// </summary>
        /// <remarks>
        /// An OCPP node's heartbeat and maintenance timers tick until the node
        /// is stopped. Its maintenance ticks every second, and each tick holds
        /// a thread of the thread pool while it waits for one lock that every
        /// node of the process shares. A station let go of without stopping
        /// its nodes left them ticking for as long as the process ran; a test
        /// run makes a station for nearly every test, and on a machine with
        /// four cores the thread pool ran dry and the station's tests hung,
        /// in whichever test came next.
        ///
        /// Here rather than when the station stops, which a start may follow:
        /// the nodes are made once, with the station, and a node that was
        /// stopped stays stopped.
        ///
        /// The servers of the display and of the local app are the same: a
        /// server's maintenance timer and its Warden tick until it is let go
        /// of, and stopping it does not end that. The node below lets go of
        /// the web interface's server and knows nothing of these. They are
        /// let go of before it, while the log they tell of a failure in is
        /// still there.
        /// </remarks>
        public override async ValueTask DisposeAsync()
        {

            try
            {
                await Stop();
            }
            finally
            {
                try
                {
                    await StopTheOCPPNodes();
                }
                finally
                {
                    try
                    {
                        await LetGoOfTheServers();
                    }
                    finally
                    {
                        await base.DisposeAsync();
                    }
                }
            }

        }

        #endregion

        #region (private) Refused(Refusal)

        /// <summary>
        /// Let go of what this station's constructor built before it found
        /// that the station cannot be, and hand back why, to be thrown.
        /// </summary>
        /// <remarks>
        /// A constructor that throws hands nobody anything to let go of. The
        /// server of the web interface, which the node below built, and the
        /// display's, where it was built already, would tick on - their
        /// maintenance timers and their Wardens - for as long as the process
        /// runs, and the node's log files would stay open. A program refused
        /// its ports ends; a test run goes on, and makes the next station.
        ///
        /// Nothing was started yet, and nothing of the station is used again,
        /// so whatever letting go of it fails at is no news beside the reason
        /// it was refused.
        /// </remarks>
        /// <param name="Refusal">Why the station cannot be.</param>
        private ArgumentException Refused(ArgumentException Refusal)
        {

            try
            {
                LetGoOfTheServers().GetAwaiter().GetResult();
            }
            catch (Exception)
            { }

            try
            {
                base.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            { }

            return Refusal;

        }

        #endregion

        #region (private) LetGoOfTheServers()

        /// <summary>
        /// Let go of the servers of the display and of the local app, each even
        /// where one before it failed, which is logged.
        /// </summary>
        private async Task LetGoOfTheServers()
        {

            await LetGoOfTheDisplay();

            if (localAppServer is not null)
            {
                try
                {
                    await localAppServer.DisposeAsync();
                }
                catch (Exception e)
                {
                    Log.Warning($"The local app server could not be let go of: {e.Message}", "localapp");
                }
            }

        }

        #endregion

        #region (private) StopTheOCPPNodes()

        /// <summary>
        /// Stop both OCPP nodes, and every one a change of the EVSEs replaced:
        /// their timers, and the connections still on them. A node replaced
        /// is stopped once it has hung up - see ConnectAgain - and here again,
        /// which does no harm, for a station let go of before that was done.
        /// </summary>
        /// <remarks>
        /// Each is stopped even where one before it failed, which is logged.
        /// </remarks>
        private async Task StopTheOCPPNodes()
        {

            AWWCPNetworkingNode[] nodes;

            lock (replacedNodes)
                nodes = [.. replacedNodes, cs01, cs02];

            EndRegistrations(nodes);

            foreach (var node in nodes)
            {
                try
                {
                    await node.Stop(Message: "The charging station is stopping.");
                }
                catch (Exception e)
                {
                    Log.Warning($"Stopping the OCPP node '{node.Id}' failed: {e.Message}", "ocpp");
                }
            }

        }

        #endregion


        #region ConfigurationJSON()

        /// <summary>
        /// What this charging station is made of, as the Configuration page of
        /// the web interface reads it: what the node below says of itself - the
        /// repositories it was built from among it, each with its commit - and
        /// on top the station, its link below the cable and its OCPP nodes.
        /// </summary>
        public override JObject ConfigurationJSON()
        {

            var json = base.ConfigurationJSON();

            // First, because it is the card the page leads with.
            json.AddFirst(new JProperty("station",    new JObject(
                              new JProperty("id",             Id?.ToString()),
                              new JProperty("vendor",         Nameplate.VendorToSay),
                              new JProperty("model",          Nameplate.ModelToSay),
                              new JProperty("serialNumber",   Nameplate.SerialNumber),
                              new JProperty("firmware",       Nameplate.FirmwareVersionToSay(BuiltFirmwareVersion())),
                              new JProperty("version",        Version),
                              new JProperty("createdAt",      CreatedAt.ToString("o")),
                              new JProperty("machine",        Environment.MachineName),
                              new JProperty("runtime",        Environment.Version.ToString()),
                              new JProperty("os",             Environment.OSVersion.ToString())
                          )));

            // One entry for each EVSE, by the name the pages give it: what is
            // up below its cable, or that nothing is.
            json.Property("log")!.AddAfterSelf(new JProperty("v2g",        new JObject(
                                                   EVSEs.Select(evse => new JProperty(
                                                       V2GLabelOf(evse.Id),
                                                       V2GLinkOf(evse.Id)?.ToJSON() ?? new JObject(
                                                           new JProperty("enabled",        false)
                                                       )
                                                   ))
                                               )));

            json.Add(new JProperty("ocpp",       new JArray(

                         new JObject(
                             new JProperty("version",      "1.6"),
                             new JProperty("role",         "Charge Point"),
                             new JProperty("id",           cs01.Id.ToString()),
                             new JProperty("vendor",       cs01.ChargePointVendor),
                             new JProperty("model",        cs01.ChargePointModel),
                             new JProperty("connectors",   new JArray(
                                 cs01.Connectors.Select(connector => new JObject(
                                     new JProperty("id",            connector.Id.ToString()),
                                     new JProperty("availability",  connector.Availability.ToString()),
                                     new JProperty("maxPower",      $"{connector.MaxPower.kW} kW")
                                 ))
                             ))
                         ),

                         new JObject(
                             new JProperty("version",      "2.1"),
                             new JProperty("role",         "Charging Station"),
                             new JProperty("id",           cs02.Id.ToString()),
                             new JProperty("vendor",       cs02.VendorName),
                             new JProperty("model",        cs02.Model),
                             new JProperty("evses",        new JArray(
                                 cs02.EVSEs.Select(evse => new JObject(
                                     new JProperty("id",            evse.Id.ToString()),
                                     new JProperty("adminStatus",   evse.AdminStatus.ToString()),
                                     new JProperty("status",        evse.Status.    ToString())
                                 ))
                             ))
                         )

                     )));

            return json;

        }

        #endregion

    }

}
