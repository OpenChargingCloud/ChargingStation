import { nodeAPI,
         request,
         type Certificate        as NodeCertificate,
         type CertificateImport  as NodeCertificateImport,
         type CertificateStore   as NodeCertificateStore,
         type NodeConfiguration,
         type NodeMe,
         type NodeResource,
         type NodeStatus,
         type Operation,
         type KnownServer,
         type PinKeys,
         type ServerJudgement,
         type ServerPins }  from '@node/api/client';
import { connectionsAPI }  from '@ocpp/api/connections';


// What every node answers - the log, name resolution, the time, the store,
// who is signed in - and how it is asked are WWCP_Node's, and every page here
// reads them from this module as before. What follows is what a charging
// station adds: its resources, what its configuration says beyond every
// node's, the kinds its store keeps, and its own routes.
export * from '@node/api/client';

// What a node that connects to its back ends keeps - its connections and what it
// proves itself with - and how it is asked are the same
// on a local controller, and are WWCP_OCPP_Node's: named here as well, so
// that every page of the station reads them from this module.
export * from '@ocpp/api/connections';


/**
 * What a role may be allowed to touch on this charging station: the node's
 * resources, and the station's eighteen - see StationAccess.
 */
export type Resource = NodeResource
                     | 'evses' | 'rfid' | 'availability' | 'power' | 'calibration'
                     | 'display' | 'session' | 'connections' | 'v2g' | 'meters' | 'providers'
                     | 'nameplate' | 'commissioning' | 'unlock' | 'monitoring' | 'authorization'
                     | 'tickets' | 'operator';

/** What somebody signed in to this station may do: an operation on a resource, written "dns:edit". */
export type Permission = `${Resource}:${Operation}`;

/** Who is signed in to the web interface. */
export type Me = NodeMe<Resource>;

/** How the station is doing right now: what every node says, and nothing beyond it. */
export type Status = NodeStatus;

/**
 * What the station is made of: every node's sections, and its own. Only the
 * shape the Configuration page relies on is named; the fields of each section
 * are rendered from whatever the station sends, and which sections there are
 * is the page's to say.
 */
export interface Configuration extends NodeConfiguration {
    station:     Record<string, unknown>;
    /** The link below the cable, as V2GLink.ToJSON() says it - or { enabled: false } where there is none. */
    v2g:         Record<string, unknown>;
    ocpp:        Record<string, unknown>[];
}

/**
 * What a certificate is for, as the node names every kind - of which this
 * station keeps the roots and TLS's four. Roots are believed, an identity is
 * presented; a server certificate is neither, but kept to recognise a server
 * by its fingerprint.
 */
export type CertificateKind = 'v2gRoot' | 'moRoot' | 'oemRoot'
                            | 'vehicle' | 'contract' | 'oemProvisioning' | 'tariffVerification'
                            | 'tlsRoot' | 'clientRoot' | 'tlsServer' | 'tlsIdentity';

/** One certificate in the store. */
export type Certificate = NodeCertificate<CertificateKind>;

/** What an import sends. */
export type CertificateImport = NodeCertificateImport<CertificateKind>;

/** The whole store, grouped the way it is shown. */
export type CertificateStore = NodeCertificateStore<CertificateKind>;


/**
 * One cable or socket of an EVSE.
 *
 * Its shape and its limit are two different kinds of fact, and the web
 * interface treats them as two: what plug is fitted takes the hardware
 * permission, what it may deliver takes the power-limit one.
 */
export interface Connector {
    /** Which one it is, counting from 1 within its EVSE. */
    id:           number;
    /** What can be plugged into it, in OCPP 2.1's vocabulary. */
    type:         string;
    /** The most this cable may deliver; never more than its EVSE. */
    maxPower_kW:  number;
}

/** One place a vehicle can be plugged into this charging station. */
export interface EVSE {
    /** Which one it is, counting from 1 as OCPP does. */
    id:                 number;
    connectors:         Connector[];
    /** The most this EVSE can deliver, through whichever cable is in use. */
    maxPower_kW:        number;
    operative:          boolean;
    /** What is written on the housing, e.g. "A". */
    physicalReference:  string | null;
    meterType:          string | null;
    meterSerialNumber:  string | null;
    /** Its id in the roaming networks, e.g. "DE*GEF*E2*1": what a charging ticket names it by. */
    evseId:             string | null;
}

/** Where a SunSpec meter is read: a host, Modbus/TLS's port 802 and unit 1 by default. */
export interface MeterEndpoint {
    host:  string;
    port:  number;
    unit:  number;
}

/** Three values of one quantity: one for each phase, and the one for them all. */
export interface PhaseValues {
    all:  number | null;
    L1:   number | null;
    L2:   number | null;
    L3:   number | null;
}

/** What a SunSpec meter said when it was last read. */
export interface MeterReading {
    at:            string;
    manufacturer:  string;
    model:         string;
    version:       string;
    serialNumber:  string;
    /** The SunSpec meter model it was read by: 201 to 204, 211 to 214. */
    sunSpecModel?: number;
    power_W:       PhaseValues;
    current_A:     PhaseValues;
    voltage_V:     PhaseValues;
    frequency_Hz:  number | null;
    imported_Wh:   number | null;
    exported_Wh:   number | null;
}

/** A TLS identity of the store, with the SunSpec role in its certificate, as a meter is shown it. */
export interface MeterIdentity {
    id:        string;
    label:     string;
    role:      string;
    subject:   string;
    notAfter?: string;
    usable?:   boolean;
}

/**
 * How the meter of one EVSE that is to be read stands: whether it is, over
 * what, and what it measures - as GET /status/meters and each "meters" event
 * say it.
 */
export interface MeterStatus {
    evse:         number;
    label:        string;
    endpoint:     MeterEndpoint;
    /**
     * "reading", or what is in the way: "connecting", "noIdentity", "untrusted", "refused", "unreachable", "notSunSpec", "failed" - or "notStarted" before the station is.
     * "unreachable" also where its last reading is older than its reading timeout: then that reading no longer counts.
     */
    state:        string;
    since?:       string;
    error?:       string | null;
    connection?:  {
        protocol:     string;
        cipherSuite:  string;
        meter:        CertificateSummary | null;
        identity:     MeterIdentity;
        judged:       string | null;
        /** How the meter describes itself: where its registers begin, the models it has, and the one it is read by. */
        sunSpec?:     { base: number; models: { id: number; address: number; length: number }[]; meter: number };
    } | null;
    reading?:     MeterReading | null;
    /** Where the latest session at its EVSE stands with it, where it signs sessions. */
    signed?:      { id: string; state: SignedSessionState; verification: string | null } | null;
}

/** Where a charging session stands with the meter that signs it. */
export type SignedSessionState = 'starting' | 'running' | 'stopping' | 'signed' | 'unsigned';

/** A charging session as the meter of its EVSE signs it, as GET /meters/sessions says it. */
export interface SignedSession {
    id:                   string;
    evse:                 number;
    startedAt:            string;
    state:                SignedSessionState;
    identificationType?:  string;
    identification?:      string;
    evseId?:              string;
    tariffText?:          string;
    stoppedAt?:           string;
    /** Why it is not signed, or not yet. */
    error?:               string;
    startValue?:          number;
    stopValue?:           number;
    energy_kWh?:          number;
    /** What ChargyCore said of the document and the key: "ValidSignature", or what is wrong. */
    verification?:        string;
    ocmf?:                string;
    publicKey?:           string;
}

/** The signed sessions, the newest first. */
export interface SignedSessions {
    timestamp:  string;
    sessions:   SignedSession[];
}

/** Every meter that is to be read, with the time at the station where it was asked. */
export interface MeterStates {
    timestamp?:  string;
    meters:      MeterStatus[];
}

/** How the meter of one EVSE is configured to be read, and what it was last believed with. */
export interface MeterLink {
    evse:        number;
    label:       string;
    /** Whether it is read at all. */
    read:        boolean;
    host:        string | null;
    port:        number | null;
    unit:        number | null;
    /** How the node's judgements name it: "10.0.0.5:802". */
    server:      string | null;
    /** The ids of the identities shown to it to read and to write; null for the least that may read, and for writing nothing. */
    identities:  { read: string | null; write: string | null };
    /** The tariff its sessions are signed with, OCMF "TT"; null for none. */
    tariffText:  string | null;
    /** The EVSE its sessions are signed at, OCMF "CI"; null for none. */
    evseId:      string | null;
    /** What it is read for; "other" where nothing says. */
    purpose:     MeterPurpose;
    /** How many seconds its last reading counts without a new one; null for the station's own. */
    readingTimeout:  number | null;
    heldTo:      ServerPins | null;
    judgement:   ServerJudgement | null;
    known:       KnownServer | null;
}

/**
 * What a meter is read for: the grid connection - summed with the other meters
 * said so -, what a plant on the site generates, or anything else.
 */
export type MeterPurpose = 'gridConnection' | 'generation' | 'other';

/** The meters page's: each EVSE's meter, and the identities a meter can be shown. */
/**
 * What the owner of a transaction is told of the meter while the transaction
 * runs: every interval seconds - 0 for never - the measurands listed, of
 * those the station's meters measure. Over OCPP 1.6 MeterValueSampleInterval
 * and MeterValuesSampledData, over 2.1 SampledDataCtrlr's TxUpdatedInterval
 * and TxUpdatedMeasurands.
 */
export interface MeterValuesConfiguration {
    interval:     number;
    measurands:   string[];
    supported:    string[];
    maxInterval:  number;
}

/** What a PUT to the meter values carries; what is left out stays. */
export interface MeterValuesUpdate {
    interval?:    number;
    measurands?:  string[];
}

/** What a charge on a ticket may take at the most: each limit optional. */
export interface TicketLimits {
    kW?:       number;
    minutes?:  number;
    kWh?:      number;
}

/**
 * What the operator takes of an EMSP's charging tickets at the most, when the
 * station starts a charge on one by itself: by EMSP, as its party ("DE*GDF"),
 * and "*" for every EMSP without an entry of its own - the "tickets" section.
 */
export interface TicketsConfiguration {
    limits:      Record<string, TicketLimits>;
    maxKW:       number;
    maxMinutes:  number;
    maxKWh:      number;
    file:        string;
}

/** A ticket issuer of an EMSP the station holds, as its CSMS gave it. */
export interface TicketIssuerState {
    algorithm:  string;
    /** The SHA-256 of its certificate, hex. */
    kid:        string;
    notAfter:   string;
    /** Whether its certificate is not over now. */
    valid:      boolean;
}

/** The status list of an EMSP the station holds: when it was signed, until when it is believed. */
export interface TicketStatusListState {
    iat:      string;
    exp:      string;
    /** How many tickets are taken back on it. */
    revoked:  number;
    /** Whether it is over now - then no ticket of that EMSP is started by the station itself. */
    over:     boolean;
}

/** What the station holds of one EMSP. */
export interface TicketEMSP {
    emsp:        string;
    issuers:     TicketIssuerState[];
    statusList:  TicketStatusListState | null;
}

/** Who the station is to a ticket: the operator's party and country, the id of each EVSE. */
export interface TicketIdentity {
    partyId:   string | null;
    country:   string | null;
    evses:     { id: number; evseId: string | null; powerTypes: string[] }[];
    /** Whether it says enough to start a charge on a ticket by itself. */
    complete:  boolean;
    /** Why not, where not. */
    why:       string | null;
}

/**
 * The key the station signs its challenge to an app with, before the app
 * hands it a charging ticket (white paper "Charging Tickets", section 10.5):
 * certified by the CPO up to its root, or - until then - not, and said so.
 */
export interface StationKeyState {
    /** What the certificate store calls it; null where no key was made yet. */
    keyId:        string | null;
    /** The SHA-256 of its public key, as hex: the key identifier of a challenge signed without a certificate. */
    fingerprint:  string | null;
    /** Its public key, as PEM. */
    publicKey:    string | null;
    algorithm:    string;
    subject:      string | null;
    certified:    boolean;
    /** The id of its certificate in the certificate store. */
    certificate:  string | null;
    issuer:       string | null;
    notAfter:     string | null;
    /** When its certificate was last asked for, and over which OCPP. */
    askedAt:      string | null;
    askedOver:    string | null;
    /** What is not as it should be: no id to sign with, no certificate, one running out. */
    warning:      string | null;
}

/** What making a new station key or asking for its certificate answers. */
export interface StationKeyAnswer extends StationKeyState {
    said:  string;
}

/**
 * What the station holds of the EMSPs' charging tickets, to start a charge on
 * one by itself (white paper "Charging Tickets", section 10).
 */
export interface Tickets {
    /** What time it is to a ticket: the station's clock, never before the floor. */
    now:         string;
    /** The latest "iat" of any status list the station ever took; null for none. */
    clockFloor:  string | null;
    /** How many of the tickets it started on are not over yet. */
    startedOn:   number;
    identity:    TicketIdentity;
    limits:      Record<string, TicketLimits>;
    emsps:       TicketEMSP[];
    stationKey:  StationKeyState;
    file:        string;
}

export interface MetersConfiguration {
    meters:      MeterLink[];
    identities:  MeterIdentity[];
    /** What a TLS root of the store is for, where it vouches for meters alone. */
    usage:       string;
    /** Where a meter does not say: its port, its unit, and how many seconds its last reading counts. */
    defaults:    { port: number; unit: number; readingTimeout: number };
    running:     boolean;
    file:        string;
}

/** A change to how one EVSE's meter is read; a blank host reads it nowhere. */
export interface MeterUpdate extends PinKeys {
    evse:          number;
    host:          string;
    port:          number | null;
    unit:          number | null;
    identities:    { read: string | null; write: string | null };
    tariffText:    string | null;
    evseId:        string | null;
    /** Left out, it stays as it is. */
    purpose?:      MeterPurpose;
    /** Seconds from 1 to 3600, or null for the station's own; left out, it stays as it is. */
    readingTimeout?:  number | null;
    pinsAsShown?:  PinKeys;
}

/** One Modbus request, as the Modbus client asks it. */
export interface ModbusAsk {
    evse:      number;
    /** 3 and 4 read, 6 and 16 write. */
    function:  number;
    address:   number;
    count?:    number;
    value?:    number;
    values?:   number[];
}

/**
 * One QueryModbus (white paper "QueryModbus"): a request asked as the
 * station talks to the meter, or signed in otherwise - with another TLS
 * identity of the store, with an ephemeral certificate or key, or with
 * nothing -, and over a WebSocket or SSH on a connection of its own.
 */
export interface ModbusQueryAsk extends ModbusAsk {
    identity?:       string;
    credentials?:    'Configured' | 'Ephemeral' | 'None';
    newConnection?:  boolean;
    unit?:           number;
    /** Seconds, for opening the connection and for the exchange, each: 1 to 60. */
    timeout?:        number;
}

/** What came of a QueryModbus, with the names OCPP 1.6 gives them. */
export interface ModbusQueryAnswer {
    status:          'Accepted' | 'Rejected';
    /** Where nothing was sent: UnknownEVSE, NoMeter, UnsupportedFunction, InvalidRequest, UnknownIdentity, IdentityDisabled, NoIdentity, NotApplicable, NotConnected, WriteRoleRequired or Busy. */
    reasonCode?:     string;
    evse?:           number;
    unit?:           number;
    function?:       number;
    address?:        number;
    count?:          number;
    /** mbaps, ws, wss or ssh. */
    transport?:      string;
    url?:            string;
    /** Existing or New. */
    connection?:     string;
    /** Answered, Exception, Untrusted, Refused, Unreachable, TimedOut or Failed. */
    outcome?:        string;
    registers?:      number[];
    exceptionCode?:  number;
    exception?:      string;
    requestPDU?:     string;
    responsePDU?:    string;
    signedInAs?:     { credentials: string; method: string; login?: string; identity?: string; role?: string; fingerprint?: string; notAfter?: string };
    meter?:          { accepted: boolean; status: string; certificateFingerprint?: string; rootFingerprint?: string; hostKeyFingerprint?: string; tlsVersion?: string; cipherSuite?: string };
    /** Milliseconds. */
    runtime?:        number;
    error?:          string;
}

/** What came back, down to the bytes. */
export interface ModbusAnswer {
    at:          string;
    endpoint:    MeterEndpoint;
    function:    number;
    name:        string;
    operation:   'read' | 'write';
    address:     number;
    count:       number;
    /** The PDU sent, in hexadecimal. */
    request:     string;
    /** "answered", "exception", or what was in the way: "noIdentity", "untrusted", "refused", "failed". */
    outcome:     string;
    identity?:   MeterIdentity;
    tls?:        { protocol: string; cipherSuite: string; meter: CertificateSummary | null; judged: string | null };
    /** The PDU that came back, in hexadecimal. */
    response?:   string;
    exception?:  { code: number; name: string };
    registers?:  { address: number; value: number }[];
    error?:      string;
    ms?:         number;
}

/** Whether an EVSE is free, charging, held or out of service. */
export type EVSEState = 'available' | 'occupied' | 'reserved' | 'inoperative';

/** A certificate as somebody checks one. */
export interface CertificateSummary {
    subject:    string;
    issuer:     string;
    notBefore:  string;
    notAfter:   string;
    sha256:     string;
}

/** What the V2G link below one EVSE is doing right now. */
export interface V2GLiveStatus {
    /** Whether the link it is to have is up. */
    up:            boolean;
    interface?:    string | null;
    endpoint?:     string | null;
    tls?:          boolean;
    /** The station's certificate, which the endpoint shows where it speaks TLS. */
    certificate?:  CertificateSummary | null;
    sdp?:          boolean;
    slac?:         boolean;
    evseId?:       string;
    mode?:         string;
    /** The last time a vehicle asked SDP where the endpoint is, and what it was told. */
    lastSDP?:      {
        at:            string;
        from:          string;
        version:       string;
        security:      string;
        transport:     string;
        accepted:      boolean;
        rejectReason:  string | null;
        answer:        { address: string; port: number; security: string } | null;
    } | null;
    /** The vehicle on the endpoint now. */
    connection?:   {
        since:     string;
        from:      string | null;
        /** "ISO 15118-2" or "ISO 15118-20", once the handshake agreed on one. */
        protocol:  string | null;
        mode:      string | null;
        tls:       { protocol: string; cipherSuite: string | null; library: string; vehicle: CertificateSummary | null } | null;
    } | null;
    /** How the last session ended. */
    lastSession?:  { endedAt: string; protocol: string; seconds: number; paused: boolean } | null;
}

/** How one EVSE stands right now, as the EVSEs page shows it. */
export interface EVSEStatus {
    id:                 number;
    /** Its physical reference, or its id where it has none. */
    label:              string;
    physicalReference:  string | null;
    status:             EVSEState;
    operative:          boolean;
    /** Charging now, and out of service once that ends. */
    closing:            boolean;
    maxPower_kW:        number;
    connectors:         Connector[];
    session:            { method: string; startedAt: string; provider: { name: string; logo: string | null } | null } | null;
    reservation:        { until: string; minutesLeft: number } | null;
    /** What is going on below its cable; null where it is to have no V2G link. */
    v2g:                V2GLiveStatus | null;
    /** What is written down about its meter, and whether it is read - what it measures is a "meters" event's. */
    meter:              { type: string | null; serialNumber: string | null; read: boolean } | null;
}

/**
 * Every EVSE of this station, as GET /status/evses answers - with the time at
 * the station - and as each "evses" event on the stream says it, without.
 */
export interface EVSEStates {
    timestamp?:  string;
    evses:       EVSEStatus[];
}

/** What a restart asked for on the page came to, as POST /restart and /restart/now say it. */
export interface RestartAnswer {
    /** Whether the station restarts now, or once what is charging has ended. */
    restart:   'now' | 'onceIdle';
    /** How many sessions were charging when it was asked. */
    sessions:  number;
    /** How many of them were ended for it. */
    ended:     number;
}

/** A message the station sends again, and to how many back ends it goes. */
export interface SentAgain {
    message:   string;
    backEnds:  number;
}

/** The EVSEs of this station, and what may be plugged into one. */
export interface EVSEConfiguration {
    evses:                   EVSE[];
    file:                    string;
    maxEVSEs:                number;
    maxConnectors:           number;
    maxPower_kW:             number;
    maxConnectorTypeLength:  number;
    /** What the whole station may draw, for context; null when nobody has said. */
    uplinkPowerLimit_kW:     number | null;
    /**
     * The connector types OCPP 2.1 names itself, for the picker. Not a closed
     * list: anything may be typed, because a plug this station has never heard
     * of is still a plug somebody can charge from.
     */
    connectorTypes:          string[];
}


/**
 * What came up on the wire below the charging cable.
 *
 * Null while the station has not been started; and every field here may
 * disagree with what was asked for, which is the reason it is sent at all.
 */
export interface V2GLinkStatus {
    /** The interface actually chosen, which need not be the one named. */
    interface:      string | null;
    linkLocal:      string | null;
    v2gEndpoint:    string | null;
    v2gTLS:         boolean;
    /** Whether SDP is really answering, not whether it was asked to. */
    sdp:            boolean;
    /** Whether it is really also answering vehicles on this machine. */
    sdpLoopback:    boolean;
    slac:           boolean;
    slacTransport:  string | null;
    slacSessions:   number;
    evseId:         string;
    /** The 10BASE-T1S bus of a megawatt coupler, where this station coordinates one. */
    t1s:            T1SBusStatus | null;
}

/** One node on the coupler's bus: the vehicle, or a sensor in a pin. */
export interface T1SNodeStatus {
    id:             number;
    name:           string;
    /** Vehicle, TemperatureSensor, and whatever else joins. */
    role:           string;
    mac:            string;
    /** Transmit opportunities per cycle: the vehicle asks for more than a sensor. */
    weight:         number;
    lastSeen:       string;
    /** Cycles in a row this node did not answer; five and it is given up for lost. */
    missed:         number;
    frames:         number;
    yields:         number;
    /** What the pin reads, where the node is a temperature sensor. */
    temperatureC:   number | null;
    /** normal, warning, overload or lost - the station's opinion of it. */
    thermal:        string | null;
}

/** The bus below a megawatt coupler, as the station coordinating it sees it. */
export interface T1SBusStatus {
    /** What the medium is: "UDP multicast 239.151.18.1:2354" or "AF_PACKET on eth1". */
    medium:         string;
    mac:            string;
    cycle:          number;
    /** Frames that arrived outside their sender's turn: a fault, or a node that is not ours. */
    outOfTurn:      number;
    /** Nodes that asked to join in the same opportunity. */
    collisions:     number;
    thermal: {
        state:      string;
        alarm:      boolean;
        warningC:   number;
        overloadC:  number;
    };
    nodes:          T1SNodeStatus[];
}

/** What one EVSE of this station offers a vehicle below its charging cable. */
export interface V2GLinkConfiguration {
    /** The EVSE it is below, by its id. */
    evse:            number;
    /** Its physical reference, or its id where it has none. */
    label:           string;
    enabled:         boolean;
    /** Whether the SECC Discovery Protocol answers vehicles. */
    sdp:             boolean;
    /** Whether it also answers a vehicle running on this same machine. */
    loopback:        boolean;
    /** The powerline interface, or null to let the station pick one. */
    interface:       string | null;
    /** 0 lets the system pick a port, which is what SDP then advertises. */
    port:            number;
    evseId:          string;
    slac:            string;
    /** Which medium the coupler's bus is on: none, auto, afpacket or udp. */
    t1sTransport:    string;
    /** The group and port of the emulated medium, or null for the library's default. */
    t1sBus:          string | null;
    t1sInterface:    string | null;
    t1sName:         string | null;
    t1sCycleMs:      number;
    t1sWarningC:     number;
    t1sOverloadC:    number;
    /** Whether the outlet behind the socket is AC or DC. */
    mode:            'ac' | 'dc';
    /** What came up, or null where nothing did. */
    link:            V2GLinkStatus | null;
}

/** What each EVSE of this station offers a vehicle below its charging cable. */
export interface V2GConfiguration {
    /**
     * Whether a V2G server certificate was passed on the command line. Not
     * settable from the page - a certificate is a file and a password - but it
     * is what decides whether an endpoint speaks TLS. The station's, and so the
     * same below every cable.
     */
    certificate:     boolean;
    /** The transports this station knows, for the picker. */
    slacTransports:  string[];
    /** The same, for the bus below a megawatt coupler. */
    t1sTransports:   string[];
    /** The group the emulation uses when none is named, for the placeholder. */
    t1sDefaultBus:   string;
    /** Whether the station has been started; nothing comes up before that. */
    running:         boolean;
    /** One for each EVSE, whether it is to have a link or not. */
    links:           V2GLinkConfiguration[];
    file:            string;
}

/** What a PUT to the V2G configuration may carry: the EVSE, and what is to change of its link. */
export interface V2GUpdate {
    /** The EVSE whose link this changes. */
    evse:        number;
    enabled?:    boolean;
    mode?:       'ac' | 'dc';
    sdp?:        boolean;
    loopback?:   boolean;
    interface?:  string | null;
    port?:       number;
    evseId?:     string;
    slac?:       string;
    t1sTransport?:   string;
    t1sBus?:         string | null;
    t1sInterface?:   string | null;
    t1sName?:        string | null;
    t1sCycleMs?:     number;
    t1sWarningC?:    number;
    t1sOverloadC?:   number;
}


/** What this station may draw from the grid, and what it could deliver. */
export interface PowerConfiguration {
    /** The most the whole station may draw; null when nobody has said. */
    uplinkPowerLimit_kW:  number | null;
    evses:                { id: number; maxPower_kW: number }[];
    /** What the EVSEs could draw together, which may legitimately be more. */
    evsesTotal_kW:        number;
    limits:               { maxUplinkPowerLimit_kW: number; maxEVSEPowerLimit_kW: number };
    file:                 string;
}

/**
 * When the screen on the front of the station is dim, and how dim.
 *
 * Both ends of the window or neither: one end is not a window. Times are
 * written the way a person writes them - "22:00" - in the station's own local
 * time, and a window that crosses midnight is the ordinary case rather than a
 * special one.
 */
export interface DisplayConfiguration {
    /** When the quiet hours begin, or null when this station keeps none. */
    dimFrom:    string | null;
    /** When they end. Earlier than dimFrom means they cross midnight. */
    dimUntil:   string | null;
    /** How bright the screen is while nothing is happening, or null for the default. */
    dimTo:      number | null;
    /** Whether it is one of them at this moment, as the station reckons it. */
    quietNow:   boolean;
    limits:     { darkestDimTo: number; defaultDimTo: number };
    /** Whether the picture walks against burn-in. Off unless it was switched on. */
    keepMoving:        boolean;
    /** The display's port as the file says it, or null for the default. */
    port:              number | null;
    /** Where the display is now, or null for a station started without one. */
    portInUse:         number | null;
    /** What --kiosk-port said at this start, which a start puts it on whatever the file says. */
    portGivenAtStart:  number | null;
    defaultPort:       number;
    /** The display's address now, or null without one. */
    url:               string | null;
    /** How long a port the display moved away from still tells screens where it went. */
    handoverSeconds:   number;
    file:       string;
}

/**
 * What a PUT to the display configuration carries: the whole section, because
 * it replaces the whole section. A null is the default - no hours, a picture
 * standing still, the port a start would give it.
 */
export interface DisplayUpdate {
    dimFrom:     string | null;
    dimUntil:    string | null;
    dimTo:       number | null;
    keepMoving:  true | null;
    port:        number | null;
}

/** What a PUT to the power configuration carries; null takes the limit away. */
export interface PowerUpdate {
    uplinkPowerLimit_kW:  number | null;
}

/**
 * Where one OCPP node of the station stands with its CSMS: not asked yet,
 * asking, accepted, told to wait - Pending or Rejected - or not answered.
 */
export interface Registration {
    state:     'NotAsked' | 'Asking' | 'Accepted' | 'Pending' | 'Rejected' | 'Unanswered';
    /** When the CSMS last answered. */
    since:     string | null;
    /** Accepted, how often a heartbeat goes, in seconds; otherwise how long until it asks again. */
    interval:  number | null;
    /** When it asks again, where it does. */
    nextTry:   string | null;
    /** Why the last BootNotification got no answer. */
    problem:   string | null;
}

/**
 * The station's nameplate: what it tells a CSMS it is in its BootNotification,
 * as the file says it - null where the file says nothing - and as it is said,
 * the defaults filled in. Each field is held to what both OCPP 1.6 and 2.1
 * take, and to printable ASCII.
 */
export interface NameplateConfiguration {
    /** The identification the file gives the station, which its OCPP nodes are named by. */
    id:               string | null;
    vendor:           string | null;
    model:            string | null;
    serialNumber:     string | null;
    firmwareVersion:  string | null;
    /** As it is said: "id" is the file's or what the station was made with, "nodes" what each OCPP node is named. */
    said:             { id: string | null; nodes: { '1.6': string; '2.1': string };
                        vendor: string; model: string; serialNumber: string | null; firmwareVersion: string };
    limits:           { id: number; vendor: number; model: number; serialNumber: number; firmwareVersion: number };
    registration:     { '1.6': Registration; '2.1': Registration };
    file:             string;
}

/**
 * A logo as the operator page shows it: the file put up over SFTP, which wins,
 * or else what the configuration file says - a URL, or a picture held in it.
 */
export interface LogoState {
    /** The file's name over SFTP, e.g. "operator.svg"; null for none. */
    file:      string | null;
    /** The URL the configuration file names; null for none, or for a picture held in it. */
    url:       string | null;
    /** Whether the configuration file holds the picture itself, as a data: URI. */
    embedded:  boolean;
}

/** An e-mobility provider the station knows, as the configuration file says it. */
export interface ProviderState {
    id:             string;
    name:           string;
    /** The starts of the UIDs of its cards. */
    tokenPrefixes:  string[];
    logo:           LogoState;
}

/**
 * Who runs the station - the "operator" section: its name, the language of
 * the display, its party id and country, changed on the Operator page; its
 * logo, its providers and what becomes of a card while the back end cannot be
 * asked, only shown there.
 */
export interface OperatorConfiguration {
    name:          string | null;
    language:      string | null;
    /** Its party in the roaming networks, e.g. "DE*GEF": who the station is to a charging ticket. */
    partyId:       string | null;
    /** The country the station stands in, two letters, e.g. "DE". */
    country:       string | null;
    /** The station's own id in the roaming networks, e.g. "DE*GEF*S2": what its challenge to an app names it by. */
    stationId:     string | null;
    logo:          LogoState;
    emps:          ProviderState[];
    /** "deny" or "allow". */
    offlineCards:  string;
    /** Whether the station starts a charge on a ticket by itself with what it says, and why not. */
    tickets:       { complete: boolean; why: string | null };
    limits:        { name: number; language: number; stationId: number };
    file:          string;
}

/** What a PUT to the operator carries: the fields given change, null takes one away. */
export interface OperatorUpdate {
    name?:      string | null;
    language?:  string | null;
    partyId?:   string | null;
    country?:   string | null;
    stationId?: string | null;
}

/** What a PUT to the nameplate carries: the whole section, a null being the default. */
export interface NameplateUpdate {
    id:               string | null;
    vendor:           string | null;
    model:            string | null;
    serialNumber:     string | null;
    firmwareVersion:  string | null;
}


/** A key that signs as a role. */
export interface SignerKey {
    /** The RFC 7638 thumbprint of the key. */
    kid:         string;
    label?:      string;
    notBefore?:  string;
    notAfter?:   string;
}

/** A role of the station, and the keys that sign as it. */
export interface SignerRole {
    role:          string;
    description?:  string;
    /** What the role may do, "resource:operation". */
    permissions:   string[];
    /** The version of the role assignment that is stored; 0 for a role that never had keys. */
    version:       number;
    keys:          SignerKey[];
    lastUsed?:     string;
    /** The role assignment as it was received, with its signatures. */
    assignment?:   Record<string, unknown>;
}

/** How the station holds what it receives to its signature policy. */
export interface SignatureSettings {
    /** "Off", "Observe" or "Enforce". */
    mode:                    string;
    acceptFormat0:           boolean;
    /** Seconds. */
    maxClockSkew:            number;
    /** Seconds. */
    maxSignatureAge:         number;
    allowFirstOwnerByCSMS:   boolean;
    allowPermissionsByCSMS:  boolean;
    /** How many owners have to sign a role assignment or a policy table. */
    quorum:                  number;
}

/** What a PUT to the signature settings carries: what changes. */
export type SignatureSettingsUpdate = Partial<SignatureSettings>;

/**
 * Signed messages: the settings of the signature policy, the policy table the
 * station was given, and its roles with the keys that sign as them.
 */
export interface Signatures {
    settings:       SignatureSettings;
    /** The signatures the station verifies, "ES256". */
    algorithms:     string[];
    hasOwner:       boolean;
    /** "systemadmin". */
    ownerRole:      string;
    policyVersion:  number;
    /** The policy table as it was received, with its signatures. */
    policy?:        Record<string, unknown>;
    roles:          SignerRole[];
    /** Why the last change could not be written down. */
    notSaved?:      string;
}


/**
 * One calibration certificate this station runs under.
 *
 * Everything below the PEM was read out of it rather than typed: an issuer
 * somebody types can disagree with the certificate it was typed from, and then
 * there is no telling which of the two the station means.
 */
export interface CalibrationCertificate {
    /** What it is called here - the name it is changed and removed by. */
    id:                 string;
    description:        string | null;
    pem:                string;
    subject:            string;
    issuer:             string;
    serialNumber:       string;
    notBefore:          string;
    notAfter:           string;
    thumbprintSHA256:   string;
    expired:            boolean;
    notYetValid:        boolean;
    /** Negative once it has run out. */
    daysLeft:           number;
}

/** The calibration certificates of this station. */
export interface CalibrationConfiguration {
    certificates:  CalibrationCertificate[];
    limits: {
        maxCertificates:       number;
        maxIdLength:           number;
        maxDescriptionLength:  number;
        maxPEMLength:          number;
        expiryWarningDays:     number;
    };
    file:          string;
}

/** One card reader this station has, and where it sits. */
export interface RFIDReader {
    id:       string;
    kind:     string;
    /** Which EVSE it belongs to, or null when it serves the whole station. */
    evse:     number | null;
    enabled:  boolean;
    /** Whether this station has a driver for this kind of reader at all. */
    hasDriver?:  boolean;
    /** Whether its cards are typed into the display rather than held against it. */
    fake?:       boolean;
}

/** The card readers of this station. */
export interface RFIDConfiguration {
    readers:     RFIDReader[];
    evses:       { id: number; label: string | null }[];
    /** The kinds this station names itself. Not a closed list. */
    kinds:       string[];
    /** The one kind whose cards are typed in. */
    fakeKind:    string;
    maxReaders:  number;
    file:        string;
}

/** What a certificate looks like on the way in: the rest is read out of the PEM. */
export interface CalibrationCertificateUpdate {
    id:            string;
    description?:  string | null;
    pem:           string;
}


/** The routes every node has, typed with what a charging station says its own of them are. */
const node = nodeAPI<{ me: Me; status: Status; configuration: Configuration; kind: CertificateKind; store: CertificateStore }>();

export const api = {

    ...node,

    display: {
        get:   ()                              => request<DisplayConfiguration>('GET', '/configuration/display'),
        // The whole section at once, because its fields are not independent
        // and a PUT replaces all of them.
        save:  (update: DisplayUpdate) => request<DisplayConfiguration>('PUT', '/configuration/display', update)
    },

    v2g: {
        get:   ()                    => request<V2GConfiguration>('GET', '/configuration/v2g'),
        /**
         * Takes the link down and brings it up again, so it answers later than
         * the other configuration calls do - and a vehicle in the middle of a
         * SLAC match goes down with it.
         */
        save:  (update: V2GUpdate)   => request<V2GConfiguration>('PUT', '/configuration/v2g', update, 30_000)
    },

    nameplate: {
        get:   ()                          => request<NameplateConfiguration>('GET', '/configuration/nameplate'),
        /**
         * The whole section at once. The station builds its OCPP nodes anew,
         * hangs up and connects again, so that a CSMS is told.
         */
        save:  (update: NameplateUpdate)   => request<NameplateConfiguration>('PUT', '/configuration/nameplate', update)
    },

    /** Who runs the station - "operator:read", and "operator:edit" to change it. */
    operator: {
        get:   ()                          => request<OperatorConfiguration>('GET', '/configuration/operator'),
        /** The fields given; taken at once. */
        save:  (update: OperatorUpdate)    => request<OperatorConfiguration>('PUT', '/configuration/operator', update)
    },

    signatures: {
        get:                ()                                              => request<Signatures>('GET',  '/configuration/signatures'),
        saveSettings:       (update: SignatureSettingsUpdate)               => request<Signatures>('PUT',  '/configuration/signatures/settings', update),
        /** A signed role assignment, checked as one received over OCPP is. */
        importRole:         (assignment: Record<string, unknown>)           => request<Signatures>('POST', '/configuration/signatures/roles', assignment),
        /** A role assignment for the owner, or { jwk, label }: once, while there is no owner. */
        installFirstOwner:  (owner: Record<string, unknown>)                => request<Signatures>('POST', '/configuration/signatures/roles/firstOwner', owner),
        removeRole:         (role: { role: string, version: number })       => request<Signatures>('POST', '/configuration/signatures/roles/remove', role),
        /** A signed policy table, checked as one received over OCPP is. */
        setPolicy:          (policy: Record<string, unknown>)               => request<Signatures>('POST', '/configuration/signatures/policy', policy),
        /** Every key of every role and the policy table are forgotten. */
        reset:              ()                                              => request<Signatures>('POST', '/configuration/signatures/reset', { confirm: 'reset' })
    },

    power: {
        get:   ()                      => request<PowerConfiguration>('GET', '/configuration/power'),
        /** null takes the limit away rather than setting it to nothing. */
        save:  (update: PowerUpdate)   => request<PowerConfiguration>('PUT', '/configuration/power', update)
    },

    /** What the station is told to do, apart from how it is configured - each a right of its own. */
    station: {
        /** Once nothing is charging any more ("reset:run"), or at once, which ends what is ("reset-immediate:run"). */
        restart:       (atOnce: boolean)  => request<RestartAnswer>('POST', atOnce ? '/restart/now' : '/restart', {}),
        /** Let go of the cable at an EVSE, where nobody is charging ("unlock:run"). */
        unlock:        (evse: number)     => request<{ evse: number; unlocked: boolean }>('POST', '/evses/unlock', { evse }),
        /** Tell every back end again how each EVSE stands ("state:run"). */
        reportStatus:  ()                 => request<SentAgain>('POST', '/status/report', {}),
        /** Register again, or send a heartbeat ("node:run"). */
        send:          (message: 'BootNotification' | 'Heartbeat') => request<SentAgain>('POST', '/ocpp/send', { message })
    },

    evses: {
        get:   ()               => request<EVSEConfiguration>('GET', '/configuration/evses'),
        /**
         * All of them at once: they are only valid together.
         *
         * Which permission this needs depends on what actually changed, and the
         * station works that out by comparing what it is sent with what it has
         * - so a 403 here can arrive for a request that a moment ago would have
         * gone through.
         */
        save:  (evses: EVSE[])  => request<EVSEConfiguration>('PUT', '/configuration/evses', { evses }),

        /**
         * How each EVSE stands right now - once, when the EVSEs page opens:
         * what changes after that comes as an "evses" event on the stream.
         */
        states: ()              => request<EVSEStates>('GET', '/status/evses')
    },

    rfid: {
        get:   ()                        => request<RFIDConfiguration>('GET', '/configuration/rfid'),
        /**
         * All of them at once. Which permission this needs depends on what
         * changed - moving a reader is not the same statement as switching one
         * off - and the station works that out by comparing.
         */
        save:  (readers: RFIDReader[])   => request<RFIDConfiguration>('PUT', '/configuration/rfid', { readers })
    },

    meters: {
        get:     ()                      => request<MetersConfiguration>('GET', '/configuration/meters'),
        /** Read anew where it is read another way now - which takes a connection, so it may take a moment. */
        save:    (update: MeterUpdate)   => request<MetersConfiguration>('PUT', '/configuration/meters', update, 30_000),
        states:  ()                      => request<MeterStates>('GET', '/status/meters'),
        /** On a connection of its own, as the identity for what it does. */
        ask:     (ask: ModbusAsk)        => request<ModbusAnswer>('POST', '/meters/modbus', ask, 30_000),
        /**
         * A QueryModbus: signed in as asked. Where nothing was sent the
         * station answers 4xx with status Rejected and the reason code; a
         * query may wait up to twice its timeout.
         */
        query:   (ask: ModbusQueryAsk)   => request<ModbusQueryAnswer>('POST', '/meters/modbus', ask, 130_000),
        /** The charging sessions the meters signed, or were to sign - with their documents. */
        sessions: ()                     => request<SignedSessions>('GET', '/meters/sessions')
    },

    /** What the owner of a transaction is told of the meter while it runs - "meters:read" and "meters:edit". */
    meterValues: {
        get:   ()                           => request<MeterValuesConfiguration>('GET', '/configuration/meterValues'),
        save:  (update: MeterValuesUpdate)  => request<MeterValuesConfiguration>('PUT', '/configuration/meterValues', update)
    },

    /** The charging tickets the station starts on by itself - "tickets:read", and "tickets:edit" for the limits and the station key. */
    tickets: {
        get:         ()                                       => request<Tickets>('GET', '/tickets'),
        limits:      ()                                       => request<TicketsConfiguration>('GET', '/configuration/tickets'),
        /** All of them at once; an EMSP left out has no limits of its own any more. */
        saveLimits:  (limits: Record<string, TicketLimits>)   => request<TicketsConfiguration>('PUT', '/configuration/tickets', { limits }),
        /** A new station key: the keys before switched off, its certificate asked for where a CSMS can be. */
        newStationKey:      ()                                => request<StationKeyAnswer>('POST', '/tickets/stationKey', {}),
        /** The certificate of the station key asked for: of a key made where there is none, or anew for the same key. */
        certifyStationKey:  ()                                => request<StationKeyAnswer>('POST', '/tickets/stationKey/certificate', {})
    },

    // The credentials and the connections - api.authentications and
    // api.connections - as every node that connects has them.
    ...connectionsAPI,

    calibration: {
        get:   ()                                             => request<CalibrationConfiguration>('GET', '/configuration/calibration'),
        /** All of them at once: what a station is certified for is one statement. */
        save:  (certificates: CalibrationCertificateUpdate[]) => request<CalibrationConfiguration>('PUT', '/configuration/calibration', { certificates })
    }

};
