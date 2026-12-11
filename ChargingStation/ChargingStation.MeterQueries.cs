/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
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
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.ChargingStation.Meters;

using URL = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// QueryModbus (white paper "QueryModbus", Whitepapers/SecureModbus/QueryModbus.md):
    /// one Modbus request to the meter of an EVSE, sent the way this station
    /// talks to it - or signed in deliberately otherwise, to prove that a meter
    /// refuses what it has to refuse -, and what came of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One answer for OCPP, the command line and the web interface: the bridge
    /// to OCPP turns it into OCPP 1.6 or 2.1, and none of the three can say
    /// something about a meter the others do not.
    /// </para>
    /// <para>
    /// The meter is held to what its configuration holds it to, and nothing a
    /// query says relaxes that; but a query learns nothing, writes nothing down
    /// and tells no security event: its answer is the report. The certificate
    /// and the role decide what may be written, not a switch of the station -
    /// and while a transaction runs at the EVSE, the station checks the role as
    /// well, as Achim decided on 2026-12-06: a write goes only with a
    /// certificate whose SunSpec role may write over Modbus/TLS, and only with
    /// the configured credentials over a WebSocket or SSH.
    /// </para>
    /// </remarks>
    public partial class ChargingStation : IModbusQueryNode
    {

        #region Data

        /// <summary>
        /// How long a query waits for opening its connection and for the
        /// exchange, each, where it says nothing.
        /// </summary>
        public static readonly TimeSpan  DefaultModbusQueryTimeout  = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The longest a query may ask to wait.
        /// </summary>
        public static readonly TimeSpan  MaxModbusQueryTimeout      = TimeSpan.FromSeconds(60);

        /// <summary>
        /// One query per meter at a time: the next is answered Busy.
        /// </summary>
        private readonly ConcurrentDictionary<Byte, SemaphoreSlim>  meterQueries  = new ();

        #endregion


        #region QueryModbusAsync(Query, CancellationToken = default)

        /// <inheritdoc/>
        public async Task<ModbusQueryResult> QueryModbusAsync(ModbusQuery        Query,
                                                              CancellationToken  CancellationToken   = default)
        {

            #region The EVSE and its meter

            // A meter named by its id is the meter of an EVSE here: its id is
            // the EVSE's number, as the meters' variables and keys name it
            // (white paper "Secure Modbus", section 9.7.3).
            if (Query.Meter is String meterId)
            {

                if (Query.EVSE is not null)
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, "Either an EVSE or a meter is to be named, not both.", Query.EVSE);

                if (!Byte.TryParse(meterId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ofEVSE) ||
                    !EVSEs.Any(evse => evse.Id == ofEVSE))
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.NoMeter,
                                                      $"This station reads no meter '{meterId}': its meters are named by the numbers of their EVSEs, {String.Join(", ", EVSEs.Select(evse => evse.Id))}.");

                Query = Query with { EVSE = ofEVSE, Meter = null };

            }

            if (Query.EVSE is null)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, "Either an EVSE or a meter is to be named.");

            if (Query.EVSE > Byte.MaxValue || !EVSEs.Any(evse => evse.Id == Query.EVSE))
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.UnknownEVSE,
                                                  $"This station has no EVSE {Query.EVSE}; it has {String.Join(", ", EVSEs.Select(evse => evse.Id))}.",
                                                  Query.EVSE);

            var evseId = (Byte) Query.EVSE.Value;

            if (MeterOf(evseId) is not EVSEMeter meter)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.NoMeter, $"No meter is read at {V2GLabelOf(evseId)}.", Query.EVSE);

            #endregion

            #region The request

            if (Query.Function is not ModbusRequest.ReadHoldingRegisters
                              and not ModbusRequest.ReadInputRegisters
                              and not ModbusRequest.WriteSingleRegister
                              and not ModbusRequest.WriteMultipleRegisters)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.UnsupportedFunction,
                                                  $"Function {Query.Function} is none QueryModbus sends: 3 reads holding registers, 4 input registers, 6 writes one register and 16 several.",
                                                  Query.EVSE);

            if (!ModbusRequest.TryMake(Query.Function, Query.Address, Query.Count, Query.Values, out var request, out var invalid))
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, invalid, Query.EVSE);

            if (Query.Unit is < 0 or > 255)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, $"The unit address {Query.Unit} is none: 0 to 255.", Query.EVSE);

            var unit     = (Byte) (Query.Unit ?? meter.Endpoint.Unit);

            if (Query.Timeout is TimeSpan asked && (asked < TimeSpan.FromSeconds(1) || asked > MaxModbusQueryTimeout))
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, $"The timeout is to be 1 to {MaxModbusQueryTimeout.TotalSeconds} seconds.", Query.EVSE);

            var timeout  = Query.Timeout ?? DefaultModbusQueryTimeout;

            #endregion

            #region How the station signs in

            var over         = meter.Endpoint.Over;
            var transport    = over is URL overURL
                                   ? overURL.ToString().Split(':')[0].ToLowerInvariant()
                                   : "mbaps";

            var credentials  = Query.Credentials ?? ModbusQueryCredentials.Configured;

            if (Query.Identity is not null && credentials != ModbusQueryCredentials.Configured)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest,
                                                  "An identity is shown instead of the configured one: it does not go together with ephemeral credentials or none.",
                                                  Query.EVSE);

            if (Query.Identity is not null && transport is "ws" or "ssh")
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.NotApplicable,
                                                  $"The meter of {V2GLabelOf(evseId)} is read over {transport}://, where no TLS client certificate is shown.",
                                                  Query.EVSE);

            CertificateEntry? named = null;

            if (Query.Identity is String identityId)
            {

                named = Certificates.Get(identityId);

                if (named is null || named.Kind != CertificateKind.TLSIdentity)
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.UnknownIdentity,
                                                      $"'{identityId}' is no TLS identity of this station's certificate store.",
                                                      Query.EVSE);

                if (!named.IsActive)
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.IdentityDisabled,
                                                      $"The TLS identity '{named.Label}' is switched off.",
                                                      Query.EVSE);

            }

            #endregion

            #region During a transaction: a write only as someone the station knows may write

            if (request.Operation == ModbusOperation.Write && Transactions.RunningAt(evseId) is not null)
            {

                String? notAllowed = null;

                if (transport == "mbaps")
                {

                    if (credentials != ModbusQueryCredentials.Configured)
                        notAllowed = $"{credentials} credentials";

                    else if (named is not null)
                    {
                        if (!TryLoadMeterIdentity(named, out var shown, AnyRole: true))
                            return ModbusQueryResult.Rejected(ModbusQueryRefusals.UnknownIdentity, $"The TLS identity '{named.Label}' has no private key this station can show.", Query.EVSE);
                        using (shown)
                            if (!MayWrite(shown.Role))
                                notAllowed = $"the identity '{named.Label}', whose role is {(shown.Role.Length > 0 ? shown.Role : "none")}";
                    }

                    else
                    {
                        var choice = IdentityFor(evseId, ModbusOperation.Write);
                        using (choice.Identity)
                            if (choice.Identity is MeterIdentity configured && !MayWrite(configured.Role))
                                notAllowed = $"the write identity '{configured.Label}', whose role is {configured.Role}";
                    }

                }

                else if (credentials != ModbusQueryCredentials.Configured || Query.Identity is not null)
                    notAllowed = Query.Identity is not null ? "a named identity" : $"{credentials} credentials";

                if (notAllowed is not null)
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.WriteRoleRequired,
                                                      $"A transaction runs at {V2GLabelOf(evseId)}, and then a write goes to its meter only as someone this station knows may write - " +
                                                      (transport == "mbaps"
                                                           ? "a certificate whose SunSpec role is GridServiceSunSpec or higher"
                                                           : "with the configured credentials of the meter's connection") +
                                                      $"; not with {notAllowed}.",
                                                      Query.EVSE);

            }

            #endregion

            #region One query per meter at a time

            var gate = meterQueries.GetOrAdd(evseId, _ => new SemaphoreSlim(1, 1));

            if (!gate.Wait(0, CancellationToken.None))
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.Busy,
                                                  $"Another QueryModbus to the meter of {V2GLabelOf(evseId)} has not been answered yet.",
                                                  Query.EVSE);

            #endregion

            try
            {

                var clock   = Stopwatch.StartNew();
                var pdu     = request.ToPDU();

                var result  = transport == "mbaps"
                                  ? await QueryOverModbusTLS(evseId, meter, request, unit, credentials, named, timeout, CancellationToken)
                                  : await QueryOverTheConnection(evseId, over!.Value, transport, request, unit, credentials, Query.Identity, Query.NewConnection, timeout, CancellationToken);

                if (!result.IsAccepted)
                    return result;

                result = result with {
                             EVSE        = Query.EVSE,
                             Unit        = unit,
                             Function    = request.Function,
                             Address     = request.Address,
                             Count       = request.Count,
                             Transport   = transport,
                             URL         = over is URL shownURL ? ShownURL(shownURL) : $"mbaps://{meter.Endpoint.Host}:{meter.Endpoint.Port}",
                             RequestPDU  = Convert.ToHexString(pdu),
                             Runtime     = clock.Elapsed
                         };

                Said(result, request, Query.AskedBy);

                return result;

            }
            finally
            {
                gate.Release();
            }

        }

        #endregion


        #region (private) QueryOverModbusTLS(EVSE, Meter, Request, Unit, Credentials, Named, Timeout, CancellationToken)

        private async Task<ModbusQueryResult> QueryOverModbusTLS(Byte                    EVSE,
                                                                 EVSEMeter               Meter,
                                                                 ModbusRequest           Request,
                                                                 Byte                    Unit,
                                                                 ModbusQueryCredentials  Credentials,
                                                                 CertificateEntry?       Named,
                                                                 TimeSpan                Timeout,
                                                                 CancellationToken       CancellationToken)
        {

            #region Whom the station shows the meter

            MeterIdentity? identity  = null;
            var            source    = "Configured";

            switch (Credentials)
            {

                case ModbusQueryCredentials.Ephemeral:
                    source    = "Ephemeral";
                    identity  = new MeterIdentity(
                                    WWCPNode.MakeEphemeralClientCertificate(Request.Operation == ModbusOperation.Read
                                                                                ? SunSpecRoles.ReadOnly
                                                                                : SunSpecRoles.GridService),
                                    [],
                                    Request.Operation == ModbusOperation.Read ? SunSpecRoles.ReadOnly : SunSpecRoles.GridService,
                                    "ephemeral",
                                    "");
                    break;

                case ModbusQueryCredentials.None:
                    source    = "None";
                    break;

                default:
                    if (Named is not null)
                    {
                        source = "Named";
                        if (!TryLoadMeterIdentity(Named, out identity, AnyRole: true))
                            return ModbusQueryResult.Rejected(ModbusQueryRefusals.UnknownIdentity, $"The TLS identity '{Named.Label}' has no private key this station can show.", EVSE);
                    }
                    else
                    {
                        var choice = IdentityFor(EVSE, Request.Operation);
                        if (choice.Identity is null)
                            return ModbusQueryResult.Rejected(ModbusQueryRefusals.NoIdentity,
                                                              choice.Why ?? $"There is no TLS identity to show the meter of {V2GLabelOf(EVSE)}.",
                                                              EVSE);
                        identity = choice.Identity;
                    }
                    break;

            }

            #endregion

            using var shown  = identity;

            var signedInAs   = new ModbusQueryClient(
                                   source,
                                   shown is null ? "None" : "Certificate",
                                   Identity:     source is "Ephemeral" or "None" ? null : shown?.Id,
                                   Role:         shown is null || shown.Role.Length == 0 ? null : shown.Role,
                                   Fingerprint:  shown is null ? null : Convert.ToHexString(SHA256.HashData(shown.Certificate.RawData)),
                                   NotAfter:     shown?.Certificate.NotAfter.ToUniversalTime()
                               );

            // Judged as the station judges its meter, but nothing learned,
            // remembered or written down as evidence.
            ServerJudgement? judgement = null;
            var endpoint     = Meter.Endpoint;
            ModbusQueryMeter? MeterFacts(String? TLSVersion = null, String? CipherSuite = null)
                => judgement is null
                       ? null
                       : new ModbusQueryMeter(judgement.Accepted,
                                              Capitalized(judgement.Outcome),
                                              judgement.CertificateFingerprint,
                                              judgement.RootFingerprint,
                                              TLSVersion:   TLSVersion,
                                              CipherSuite:  CipherSuite);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

            try
            {

                await using var connection = await ModbusTLSConnection.Open(
                                                       endpoint.Host,
                                                       endpoint.Port,
                                                       NameResolver,
                                                       shown?.Certificate,
                                                       shown?.Intermediates ?? [],
                                                       (sender, certificate, chain, errors) => {
                                                           judgement = JudgeServer(MeterCertificateUsage,
                                                                                   endpoint.Server,
                                                                                   metersFile.MeterOf(EVSE)?.Pins,
                                                                                   certificate as X509Certificate2,
                                                                                   chain,
                                                                                   errors,
                                                                                   Evidence:  false,
                                                                                   Learn:     null,
                                                                                   Remember:  false);
                                                           return judgement.Accepted;
                                                       },
                                                       Timeout,
                                                       timeout.Token
                                                   );

                var tlsVersion  = connection.Protocol switch {
                                      System.Security.Authentication.SslProtocols.Tls13 => "TLSv1.3",
                                      System.Security.Authentication.SslProtocols.Tls12 => "TLSv1.2",
                                      var other                                         => other.ToString()
                                  };

                var response    = await connection.Exchange(Unit, Request.ToPDU(), Timeout, timeout.Token);

                return Answered(Request, response, "New", signedInAs, MeterFacts(tlsVersion, connection.CipherSuite));

            }
            catch (Exception e) when (!CancellationToken.IsCancellationRequested)
            {
                return new ModbusQueryResult(
                           null,
                           Connection:  "New",
                           Outcome:     WWCPNode.MeterQueryOutcomeOf(e, e is OperationCanceledException, judgement is { Accepted: false }),
                           SignedInAs:  signedInAs,
                           Meter:       MeterFacts(),
                           Error:       judgement is { Accepted: false }
                                            ? $"The meter at {endpoint} is not believed: {String.Join(" ", judgement.Steps.Where(step => step.Level == "error").Select(step => step.Text))}"
                                            : e.GetBaseException().Message
                       );
            }

        }

        #endregion

        #region (private) QueryOverTheConnection(EVSE, Over, Transport, Request, Unit, Credentials, Identity, NewConnection, Timeout, CancellationToken)

        private async Task<ModbusQueryResult> QueryOverTheConnection(Byte                    EVSE,
                                                                     URL                     Over,
                                                                     String                  Transport,
                                                                     ModbusRequest           Request,
                                                                     Byte                    Unit,
                                                                     ModbusQueryCredentials  Credentials,
                                                                     String?                 Identity,
                                                                     Boolean                 NewConnection,
                                                                     TimeSpan                Timeout,
                                                                     CancellationToken       CancellationToken)
        {

            if (MeterConnectionOf(Over) is not { } connection)
                return ModbusQueryResult.Rejected(ModbusQueryRefusals.NotConnected,
                                                  $"No connection to an energy meter at {ShownURL(Over)} is written down.",
                                                  EVSE);

            var answer = await QueryMeterAsync(connection.Id,
                                               Unit,
                                               Request.ToPDU(),
                                               Identity is not null
                                                   ? MeterQuerySignIn.Named
                                                   : Credentials switch {
                                                         ModbusQueryCredentials.Ephemeral  => MeterQuerySignIn.Ephemeral,
                                                         ModbusQueryCredentials.None       => MeterQuerySignIn.None,
                                                         _                                 => MeterQuerySignIn.Configured
                                                     },
                                               Identity,
                                               NewConnection,
                                               Timeout,
                                               CancellationToken);

            switch (answer.Outcome)
            {

                case "NotConnected":
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.NotConnected, answer.Error ?? "The connection to the meter is not up.", EVSE);

                case "NotApplicable":
                    return ModbusQueryResult.Rejected(ModbusQueryRefusals.NotApplicable, answer.Error ?? "The transport cannot sign in that way.", EVSE);

            }

            var signedInAs  = new ModbusQueryClient(answer.SignedInAs ?? "Configured",
                                                    answer.Method     ?? "None",
                                                    Login:        answer.Login,
                                                    Identity:     answer.Identity,
                                                    Fingerprint:  answer.Fingerprint,
                                                    NotAfter:     answer.NotAfter);

            var meter       = answer.MeterAccepted is Boolean accepted && answer.MeterStatus is String status
                                  ? new ModbusQueryMeter(accepted, status,
                                                         answer.CertificateFingerprint,
                                                         answer.RootFingerprint,
                                                         answer.HostKeyFingerprint)
                                  : null;

            return answer.Outcome == "Answered" && answer.ResponsePDU is Byte[] response
                       ? Answered(Request, response, answer.Connection, signedInAs, meter)
                       : new ModbusQueryResult(null,
                                               Connection:  answer.Connection,
                                               Outcome:     answer.Outcome,
                                               SignedInAs:  signedInAs,
                                               Meter:       meter,
                                               Error:       answer.Error);

        }

        #endregion


        #region (private static) Answered(Request, Response, Connection, SignedInAs, Meter)

        /// <summary>
        /// What the meter answered: registers, a write done, or an exception.
        /// </summary>
        private static ModbusQueryResult Answered(ModbusRequest       Request,
                                                  Byte[]              Response,
                                                  String              Connection,
                                                  ModbusQueryClient   SignedInAs,
                                                  ModbusQueryMeter?   Meter)
        {

            var responsePDU = Convert.ToHexString(Response);

            if (ModbusPDU.TryGetException(Response) is ModbusExceptionCode code)
                return new ModbusQueryResult(null,
                                             Connection:     Connection,
                                             Outcome:        "Exception",
                                             ExceptionCode:  (Byte) code,
                                             Exception:      code.ToString(),
                                             ResponsePDU:    responsePDU,
                                             SignedInAs:     SignedInAs,
                                             Meter:          Meter);

            try
            {
                return new ModbusQueryResult(null,
                                             Connection:   Connection,
                                             Outcome:      "Answered",
                                             Registers:    Request.Operation == ModbusOperation.Read ? ModbusPDU.DecodeReadResponse(Response) : null,
                                             ResponsePDU:  responsePDU,
                                             SignedInAs:   SignedInAs,
                                             Meter:        Meter);
            }
            catch (Exception e)
            {
                return new ModbusQueryResult(null,
                                             Connection:   Connection,
                                             Outcome:      "Failed",
                                             ResponsePDU:  responsePDU,
                                             SignedInAs:   SignedInAs,
                                             Meter:        Meter,
                                             Error:        $"The meter's answer could not be read: {e.Message}");
            }

        }

        #endregion

        #region (private) Said(Result, Request, AskedBy)

        /// <summary>
        /// Every QueryModbus in the log, with who asked, whom the station showed
        /// the meter, and what came back - a write as a change of the meter.
        /// </summary>
        private void Said(ModbusQueryResult  Result,
                          ModbusRequest      Request,
                          String             AskedBy)
        {

            var said = $"{V2GLabelOf((Byte) Result.EVSE!.Value)}: {Request} asked the meter at {Result.URL} for '{AskedBy}', " +
                       $"signed in {Result.SignedInAs?.Credentials.ToLowerInvariant()} ({Result.SignedInAs?.Method}" +
                       (Result.SignedInAs?.Role  is String role  ? $", {role}"  : "") +
                       (Result.SignedInAs?.Login is String login ? $", as '{login}'" : "") +
                       $"), over a {Result.Connection?.ToLowerInvariant()} connection: {Result.Outcome}" +
                       (Result.Exception is String exception ? $", {exception}" : "") +
                       (Result.Error     is String error     ? $" - {error}"     : "") + ".";

            if (Request.Operation == ModbusOperation.Write)
                Log.Notice(said, "meter", "modbus", "query");
            else
                Log.Info  (said, "meter", "modbus", "query");

        }

        #endregion

        #region (static) TryReadModbusQuery(JSON, AskedBy, out Query, out Error)

        /// <summary>
        /// The words of QueryModbus that the web interface and the command line
        /// add to a request by hand: unit, identity, credentials, newConnection
        /// and timeout.
        /// </summary>
        public static readonly String[] ModbusQueryKeys = [ "unit", "identity", "credentials", "newConnection", "timeout" ];

        /// <summary>
        /// A QueryModbus as the web interface sends it, with the names of OCPP 1.6
        /// (white paper "QueryModbus", section 4): evse, function, address,
        /// count, value or values, unit, identity, credentials, newConnection,
        /// timeout in seconds. Whether the request makes sense is the station's
        /// to say, as for OCPP; here only the types are read.
        /// </summary>
        public static Boolean TryReadModbusQuery(JObject                                 JSON,
                                                 String                                  AskedBy,
                                                 [NotNullWhen(true)]  out ModbusQuery?   Query,
                                                 [NotNullWhen(false)] out String?        Error)
        {

            Query  = null;
            Error  = null;

            Int64? Number(String Key)
                => JSON[Key] is JValue { Type: JTokenType.Integer } value ? value.Value<Int64>() : null;

            foreach (var key in new[] { "evse", "function", "address", "count", "value", "unit", "timeout" })
                if (JSON[key] is JToken token && token.Type is not JTokenType.Null and not JTokenType.Integer)
                {
                    Error = $"'{key}' is to be a whole number.";
                    return false;
                }

            if (Number("evse") is not Int64 evse || evse is < 0 or > UInt32.MaxValue)
            {
                Error = "'evse' names the EVSE whose meter is asked.";
                return false;
            }

            if (Number("function") is not Int64 function || Number("address") is not Int64 address)
            {
                Error = "'function' and 'address' say what is asked.";
                return false;
            }

            List<Int64>? values = null;

            if (JSON["values"] is JToken valuesJSON && valuesJSON.Type != JTokenType.Null)
            {
                if (valuesJSON is not JArray array || array.Any(value => value.Type != JTokenType.Integer))
                {
                    Error = "'values' is to be a list of whole numbers.";
                    return false;
                }
                values = [.. array.Select(value => value.Value<Int64>())];
            }

            if (Number("value") is Int64 single)
            {
                if (values is not null)
                {
                    Error = "Either 'value' or 'values', not both.";
                    return false;
                }
                values = [ single ];
            }

            String? identity = null;

            if (JSON["identity"] is JToken identityJSON && identityJSON.Type != JTokenType.Null)
            {
                if (identityJSON.Type != JTokenType.String || identityJSON.Value<String>()!.Trim().Length == 0)
                {
                    Error = "'identity' is the id of a TLS identity of the certificate store.";
                    return false;
                }
                identity = identityJSON.Value<String>()!.Trim();
            }

            ModbusQueryCredentials? credentials = null;

            if (JSON["credentials"] is JToken credentialsJSON && credentialsJSON.Type != JTokenType.Null)
            {
                if (credentialsJSON.Type != JTokenType.String ||
                    !Enum.TryParse<ModbusQueryCredentials>(credentialsJSON.Value<String>(), true, out var parsed) ||
                    !Enum.IsDefined(parsed) ||
                    Int64.TryParse(credentialsJSON.Value<String>(), out _))
                {
                    Error = "'credentials' is Configured, Ephemeral or None.";
                    return false;
                }
                credentials = parsed;
            }

            var newConnection = false;

            if (JSON["newConnection"] is JToken newJSON && newJSON.Type != JTokenType.Null)
            {
                if (newJSON.Type != JTokenType.Boolean)
                {
                    Error = "'newConnection' is true or false.";
                    return false;
                }
                newConnection = newJSON.Value<Boolean>();
            }

            Query = new ModbusQuery((UInt32) evse,
                                    function,
                                    address,
                                    Number("count"),
                                    values,
                                    Number("unit"),
                                    identity,
                                    credentials,
                                    newConnection,
                                    Number("timeout") is Int64 seconds
                                        ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 86400))
                                        : null,
                                    AskedBy);

            return true;

        }

        #endregion

        #region (static) ModbusQueryJSON(Result)

        /// <summary>
        /// What came of a QueryModbus, with the names of OCPP 1.6 (white paper
        /// "QueryModbus", section 4): status, reasonCode, evse, unit, function,
        /// address, count, transport, url, connection, outcome, registers,
        /// exceptionCode, exception, requestPDU, responsePDU, signedInAs, meter,
        /// runtime in milliseconds, error.
        /// </summary>
        public static JObject ModbusQueryJSON(ModbusQueryResult Result)
        {

            var json = new JObject(new JProperty("status", Result.IsAccepted ? "Accepted" : "Rejected"));

            void Add(String Key, Object? Value)
            {
                if (Value is not null)
                    json.Add(Key, Value as JToken ?? JToken.FromObject(Value));
            }

            Add("reasonCode",     Result.RejectedWith);
            Add("evse",           Result.EVSE);
            Add("unit",           Result.Unit);
            Add("function",       Result.Function);
            Add("address",        Result.Address);
            Add("count",          Result.Count);
            Add("transport",      Result.Transport);
            Add("url",            Result.URL);
            Add("connection",     Result.Connection);
            Add("outcome",        Result.Outcome);
            Add("registers",      Result.Registers is null ? null : new JArray(Result.Registers.Select(register => (Int32) register)));
            Add("exceptionCode",  Result.ExceptionCode);
            Add("exception",      Result.Exception);
            Add("requestPDU",     Result.RequestPDU);
            Add("responsePDU",    Result.ResponsePDU);

            if (Result.SignedInAs is ModbusQueryClient client)
            {
                var signedInAs = new JObject(new JProperty("credentials", client.Credentials),
                                             new JProperty("method",      client.Method));
                if (client.Login       is String login)        signedInAs.Add("login",       login);
                if (client.Identity    is String identity)     signedInAs.Add("identity",    identity);
                if (client.Role        is String role)         signedInAs.Add("role",        role);
                if (client.Fingerprint is String fingerprint)  signedInAs.Add("fingerprint", fingerprint);
                if (client.NotAfter    is DateTimeOffset end)  signedInAs.Add("notAfter",    end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                json.Add("signedInAs", signedInAs);
            }

            if (Result.Meter is ModbusQueryMeter meter)
            {
                var facts = new JObject(new JProperty("accepted", meter.Accepted),
                                        new JProperty("status",   meter.Status));
                if (meter.CertificateFingerprint is String certificate)  facts.Add("certificateFingerprint", certificate);
                if (meter.RootFingerprint        is String root)         facts.Add("rootFingerprint",        root);
                if (meter.HostKeyFingerprint     is String hostKey)      facts.Add("hostKeyFingerprint",     hostKey);
                if (meter.TLSVersion             is String tlsVersion)   facts.Add("tlsVersion",             tlsVersion);
                if (meter.CipherSuite            is String cipherSuite)  facts.Add("cipherSuite",            cipherSuite);
                json.Add("meter", facts);
            }

            Add("runtime",        Result.Runtime is TimeSpan runtime ? (Int64) runtime.TotalMilliseconds : null);
            Add("error",          Result.Error);

            return json;

        }

        #endregion

        #region (private static) MayWrite(Role)

        /// <summary>
        /// Whether a SunSpec role may write: GridServiceSunSpec or higher.
        /// </summary>
        private static Boolean MayWrite(String? Role)

            => Role is SunSpecRoles.GridService
                    or SunSpecRoles.NetworkAdministrator
                    or SunSpecRoles.SuperAdministrator;

        #endregion

    }

}
