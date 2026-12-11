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

using System.Globalization;
using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Meters;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The meters of this station in its OCPP 2.1 Device Model:
    /// ModbusTLSClientController, an instance for each EVSE - where its meter
    /// is read and as whom - and one without a name for the TLS identities
    /// there are to be shown.
    /// </summary>
    /// <remarks>
    /// What a CSMS writes there is a change to the "meters" section, as the
    /// page makes it: written into the configuration file, and the meter read
    /// anew where it is read another way now.
    /// </remarks>
    public partial class ChargingStation
    {

        #region (private) AttachTheMeterComponents(Node)

        /// <summary>
        /// Give the OCPP 2.1 node its ModbusTLSClientController: one for each
        /// EVSE it was built with, and the one without a name - and the OCPP
        /// 1.6 node the configuration keys of the meters.
        /// </summary>
        /// <remarks>
        /// The node is built anew whenever the EVSEs change, so its instances
        /// follow them. The configuration keys of OCPP 1.6, "meters.<n>.*",
        /// stand for the same variables and are read from the same source
        /// (white paper "Secure Modbus", section 9.6).
        /// </remarks>
        private void AttachTheMeterComponents(OCPPv1_6.TestChargePointNode         ChargePoint,
                                              OCPPv2_1.CS.TestChargingStationNode  Node)
        {

            ChargePoint.AddConfigurationKeySource(new protocols.OCPP.Node.ModbusTLSClientKeys16(
                                                      new MeterSource(this),
                                                      line => Log.Info(line, "meter", "ocpp", "configuration")
                                                  ));

            var shown = Node.GetComponentConfigs(nameof(OCPPv2_1.ModbusTLSClientController)).
                             OfType<OCPPv2_1.ModbusTLSClientController>().
                             ToArray();

            foreach (var component in OCPPv2_1.ModbusTLSClientController.AllOf(new MeterSource(this)))
                if (!shown.Any(instance => instance.Meter == component.Meter))
                    Node.AddComponent(component);

        }

        #endregion

        #region (private) MeterControllerValue(Variable) / MeterValue(EVSE, Variable)

        private String? MeterControllerValue(String Variable)

            => Variable switch {
                   "Identities"  => String.Join(",", MeterIdentitiesJSON().
                                                         OfType<JObject>().
                                                         Select(identity => $"{identity.Value<String>("id")}={identity.Value<String>("role")}")),
                   "Meters"      => String.Join(",", EVSEs.Where (evse => metersFile.MeterOf(evse.Id) is not null).
                                                           Select(evse => evse.Id.ToString(CultureInfo.InvariantCulture))),
                   _             => null
               };

        private String? MeterValue(Byte    EVSE,
                                   String  Variable)
        {

            var meter = metersFile.MeterOf(EVSE);

            return Variable switch {
                       "URL"            => meter is null ? "" : URLOf(meter.Endpoint),
                       "Unit"           => (meter?.Endpoint.Unit ?? MeterEndpoint.DefaultUnit).ToString(CultureInfo.InvariantCulture),
                       "ReadIdentity"   => meter?.ReadIdentity  ?? "",
                       "WriteIdentity"  => meter?.WriteIdentity ?? "",
                       "ReadRole"       => meter is null ? "" : RoleOf(EVSE, ModbusOperation.Read),
                       "WriteRole"      => meter is null ? "" : RoleOf(EVSE, ModbusOperation.Write),
                       "State"          => meter is null
                                               ? "notRead"
                                               : MeterOf(EVSE)?.State ?? "notStarted",
                       "Purpose"        => (meter?.Purpose ?? MeterPurpose.Other) switch {
                                               MeterPurpose.GridConnection  => "GridConnection",
                                               MeterPurpose.Generation      => "Generation",
                                               _                            => "Other"
                                           },
                       "ReadingTimeout" => meter?.ReadingTimeout is TimeSpan timeout
                                               ? ((Int64) timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)
                                               : "",
                       "PowerImported"  => MeterOf(EVSE)?.Reading?.Power_W.All is Decimal drawn
                                               ? Math.Max(drawn, 0m).ToString(CultureInfo.InvariantCulture)
                                               : "",
                       "PowerExported"  => MeterOf(EVSE)?.Reading?.Power_W.All is Decimal back
                                               ? Math.Max(-back, 0m).ToString(CultureInfo.InvariantCulture)
                                               : "",
                       "EnergyImported" => MeterOf(EVSE)?.Reading?.Imported_Wh?.ToString(CultureInfo.InvariantCulture) ?? "",
                       "EnergyExported" => MeterOf(EVSE)?.Reading?.Exported_Wh?.ToString(CultureInfo.InvariantCulture) ?? "",
                       "ReadAt"         => MeterOf(EVSE)?.Reading?.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) ?? "",
                       _                => MeterConnectionValue(meter, Variable) ?? MeterTLSValue(meter, Variable)
                   };

        }

        /// <summary>
        /// The variables of what the meter's certificate is held to, and how it
        /// was judged at its last handshake: as for a name server (white paper
        /// "Secure Modbus", section 9.1). Empty, and the defaults, where the
        /// meter is read without TLS of its own - over ws:// or ssh://, or
        /// nowhere.
        /// </summary>
        private String? MeterTLSValue(MeterConfiguration?  Meter,
                                      String               Variable)
        {

            if (!MeterPinVariables.Contains(Variable, StringComparer.OrdinalIgnoreCase) &&
                !MeterJudgementVariables.Contains(Variable, StringComparer.OrdinalIgnoreCase))
                return null;

            var server     = JudgedAs(Meter);
            var pins       = server is null ? null : PinsOf(Meter!);
            var judgement  = server is null ? null : LastJudgementOf(MeterCertificateUsage, server);

            return Variable switch {
                       "CertificatePins"         => String.Join(",", pins?.Certificates ?? []),
                       "RootPins"                => String.Join(",", pins?.Roots        ?? []),
                       "RootCAs"                 => pins?.RootGroup ?? "",
                       "OnPinMismatch"           => Capitalized((pins?.OnMismatch ?? PinMismatch.Refuse).AsText()),
                       "TrustOnFirstUse"         => Capitalized(pins?.TrustOnFirstUse.AsText() ?? "none"),
                       "Problem"                 => judgement is { Accepted: false } ? "true" : "false",
                       "CertificateStatus"       => judgement is null ? "" : Capitalized(judgement.Outcome),
                       "CertificateFingerprint"  => judgement?.CertificateFingerprint ?? "",
                       "RootFingerprint"         => judgement?.RootFingerprint        ?? "",
                       "KnownSince"              => server is not null && KnownServers.Get(MeterCertificateUsage, server) is KnownServer known
                                                        ? known.Since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
                                                        : "",
                       _                         => null
                   };

            static String Capitalized(String Word)
                => Word.Length > 0 ? Char.ToUpperInvariant(Word[0]) + Word[1..] : Word;

        }

        /// <summary>
        /// What the certificate of a meter read over TLS is held to: what its
        /// entry says over Modbus/TLS, what its connection says over wss:// -
        /// null for nothing, and where no such connection is written down.
        /// </summary>
        private ServerPins? PinsOf(MeterConfiguration Meter)

            => Meter.Endpoint.Over is org.GraphDefined.Vanaheimr.Hermod.HTTP.URL over
                   ? MeterConnectionOf(over) is { IsKeyPinned: false } connection ? connection.Pins : null
                   : Meter.Pins;

        /// <summary>
        /// The variables of a meter that say what it is read for and how long a
        /// reading of it counts (white paper "Secure Modbus", section 9.7.3).
        /// </summary>
        private static readonly String[] MeterSettingVariables    = [ "Purpose", "ReadingTimeout" ];

        /// <summary>
        /// The variables of a meter that say what it read last, as long as that
        /// counts (section 9.7.3).
        /// </summary>
        private static readonly String[] MeterReadingVariables    = [ "PowerImported", "PowerExported", "EnergyImported", "EnergyExported", "ReadAt" ];

        /// <summary>
        /// The variables of a meter that say what its certificate is held to.
        /// </summary>
        private static readonly String[] MeterPinVariables        = [ "CertificatePins", "RootPins", "RootCAs", "OnPinMismatch", "TrustOnFirstUse" ];

        /// <summary>
        /// The variables of a meter that say how it was judged at its last handshake.
        /// </summary>
        private static readonly String[] MeterJudgementVariables  = [ "Problem", "CertificateStatus", "CertificateFingerprint", "RootFingerprint", "KnownSince" ];

        /// <summary>
        /// Where a meter is read, as a URL: mbaps:// for Modbus/TLS, or the
        /// connection it is read over - without a password somebody wrote into it.
        /// </summary>
        private static String URLOf(MeterEndpoint Endpoint)

            => Endpoint.Over is org.GraphDefined.Vanaheimr.Hermod.HTTP.URL over
                   ? ShownURL(over)
                   : $"mbaps://{Endpoint.Server}";

        /// <summary>
        /// A URL as it is shown: without a password somebody wrote into it.
        /// </summary>
        private static String ShownURL(org.GraphDefined.Vanaheimr.Hermod.HTTP.URL URL)

            => Regex.Replace(URL.ToString(), "^([A-Za-z][A-Za-z0-9+.-]*://[^/@:]*):[^/@]*@", "$1@");

        /// <summary>
        /// The SunSpec role of the identity the meter of an EVSE is shown for
        /// a read or a write right now; empty where it is shown none.
        /// </summary>
        private String RoleOf(Byte             EVSE,
                              ModbusOperation  Operation)
        {

            var choice = IdentityFor(EVSE, Operation);

            using (choice.Identity)
                return choice.Identity?.Role ?? "";

        }

        #endregion

        #region (private) TrySetMeterVariables(EVSE, Values, out Changed, out Error)

        /// <summary>
        /// How the meter of an EVSE is read after the given variables were set:
        /// null for nowhere - or why they cannot be set.
        /// </summary>
        /// <param name="ConnectionPins">What the server of the wss:// connection the meter is read over is to be held to, where the request says so: the connection's, and not the meter's entry.</param>
        /// <param name="ConnectionPlan">What the request makes of the connection the meter is read over - one it makes, where none goes to its URL (G8).</param>
        private Boolean TrySetMeterVariables(Byte                                         EVSE,
                                             IReadOnlyDictionary<String, String>           Values,
                                             out MeterConfiguration?                      Changed,
                                             out (String Connection, ServerPins? Pins)?   ConnectionPins,
                                             out MeterConnectionPlan?                     ConnectionPlan,
                                             out String?                                  Error)
        {

            var meter = metersFile.MeterOf(EVSE);
            var where = $"{nameof(OCPPv2_1.ModbusTLSClientController)}[{EVSE}]";

            Changed         = meter;
            ConnectionPins  = null;
            ConnectionPlan  = null;
            Error           = null;

            // What the pins of a connection made for the meter are, where the
            // request makes one.
            ServerPins? pinsOfANewConnection = null;

            #region Where it is read: URL and Unit

            if (Values.ContainsKey("URL") || Values.ContainsKey("Unit"))
            {

                var url = Values.TryGetValue("URL", out var sentURL)
                              ? sentURL.Trim()
                              : meter is null ? "" : URLOf(meter.Endpoint);

                if (url.Length == 0)
                {

                    if (Values.ContainsKey("Unit") && !Values.ContainsKey("URL"))
                    {
                        Error = $"No meter is read at EVSE {EVSE}: its URL is to be set in the same request.";
                        return false;
                    }

                    // Read nowhere: whom it is shown is gone with it.
                    Changed = null;
                    return Values.Keys.All(name => name is "URL" or "Unit" || Values[name].Length == 0) ||
                           Fail($"No meter is read at EVSE {EVSE} once its URL is empty: whom it is shown cannot be set as well.", out Error);

                }

                // The password of a connection the meter is read over stays,
                // where the URL sent is the one shown without it.
                if (meter?.Endpoint.Over is not null && url == URLOf(meter.Endpoint))
                    url = meter.Endpoint.Over.ToString();

                var json = new JObject(new JProperty("url", url));

                if (Values.TryGetValue("Unit", out var unit))
                    json["unit"] = Int64.Parse(unit, CultureInfo.InvariantCulture);
                else if (meter is not null)
                    json["unit"] = meter.Endpoint.Unit;

                if (!MeterEndpoint.TryParse(json, where, out var endpoint, out Error))
                    return false;

                Changed = meter is null
                              ? new MeterConfiguration(EVSE, endpoint!)
                              : meter with {
                                    Endpoint  = endpoint!,
                                    // What its certificate was held to is of the meter
                                    // it was: another one is not held to it.
                                    Pins      = endpoint!.Server == meter.Endpoint.Server ? meter.Pins : null
                                };

            }

            else if (meter is null)
            {
                Error = $"No meter is read at EVSE {EVSE}: its URL is to be set in the same request.";
                return false;
            }

            #endregion

            #region As whom: ReadIdentity and WriteIdentity

            foreach (var (name, what) in new[] { ("ReadIdentity", "read"), ("WriteIdentity", "write") })
            {

                if (!Values.TryGetValue(name, out var sent))
                    continue;

                var id = sent.Trim().ToLowerInvariant();

                if (id.Length > 0)
                {

                    if (Certificates.Get(id) is not CertificateEntry entry || entry.Kind != CertificateKind.TLSIdentity)
                        return Fail($"'{id}' is no TLS identity of the certificate store, so it cannot be shown to the meter to {what}.", out Error);

                    if (!TryLoadMeterIdentity(entry, out var identity))
                        return Fail($"The TLS identity '{entry.Label}' carries no SunSpec role a meter knows, or has no private key, so a meter would not let it {what}.", out Error);

                    identity.Dispose();

                }

                Changed = name == "ReadIdentity"
                              ? Changed! with { ReadIdentity  = id.Length > 0 ? id : null }
                              : Changed! with { WriteIdentity = id.Length > 0 ? id : null };

            }

            #endregion

            #region What it is read for, and how long a reading counts: Purpose and ReadingTimeout

            if (Values.TryGetValue("Purpose", out var purposeSent))
            {

                if (MeterPurposeExtensions.TryParse(purposeSent) is not MeterPurpose purpose)
                    return Fail($"{where}.Purpose must be GridConnection, Generation or Other.", out Error);

                Changed = Changed! with { Purpose = purpose };

            }

            if (Values.TryGetValue("ReadingTimeout", out var timeoutSent))
                Changed = Changed! with {
                              ReadingTimeout = timeoutSent.Trim().Length == 0
                                                   ? null
                                                   : TimeSpan.FromSeconds(Int64.Parse(timeoutSent.Trim(), CultureInfo.InvariantCulture))
                          };

            #endregion

            #region What its certificate is held to: CertificatePins, RootPins, RootCAs, OnPinMismatch, TrustOnFirstUse

            if (MeterPinVariables.Any(Values.ContainsKey))
            {

                // Where the meter is read once the request is set: a URL sent
                // with the pins is the one they are of.
                var over = Changed!.Endpoint.Over;

                if (JudgedAs(Changed) is null)
                    return Fail($"The meter of EVSE {EVSE} is read over {URLOf(Changed.Endpoint)}, without TLS of its own: there is no certificate of it to hold it to.", out Error);

                ConnectionEntry? connection = null;

                if (over is org.GraphDefined.Vanaheimr.Hermod.HTTP.URL overURL)
                {

                    // None goes to its URL: the one the request makes is held
                    // to them (G8).
                    connection = MeterConnectionOf(overURL);

                    if (connection?.IsKeyPinned == true)
                        return Fail($"The connection '{connection.Description.FirstText()}' knows its server by the pin of its key, and asks no CA: there is no certificate to hold it to.", out Error);

                }

                if (!TryPinsAfter(over is null ? Changed.Pins : connection?.Pins, Values, where, out var pins, out Error))
                    return false;

                if (over is null)
                    Changed = Changed with { Pins = pins };

                else if (connection is null)
                    pinsOfANewConnection = pins;

                else
                    ConnectionPins = (connection.Id, pins);

            }

            #endregion

            #region The connection it is read over: Login, Password, TOTPSecret, ClientIdentity, SSH... (G8)

            var saysConnection = MeterConnectionVariables.Any(Values.ContainsKey);

            if (Changed?.Endpoint.Over is not org.GraphDefined.Vanaheimr.Hermod.HTTP.URL readOver)
            {
                if (saysConnection && Changed is not null)
                    return Fail($"The meter of EVSE {EVSE} is read over Modbus/TLS at {URLOf(Changed.Endpoint)}, and not over a connection of this station: " +
                                $"{MeterConnectionVariables.First(Values.ContainsKey)} is of a connection.", out Error);
            }

            // Where the URL is set, a connection is made for it, or switched
            // on; where what is set is of the connection, it is changed.
            else if (Values.ContainsKey("URL") || saysConnection || pinsOfANewConnection is not null)
            {

                if (!TryPlanMeterConnection(EVSE, readOver, Values, out ConnectionPlan, out Error))
                    return false;

                ConnectionPlan = ConnectionPlan! with { Pins = pinsOfANewConnection };

            }

            #endregion

            return true;

            static Boolean Fail(String Why, out String? Error)
            {
                Error = Why;
                return false;
            }

        }

        #endregion

        #region (private static) TryPinsAfter(Now, Values, Where, out Pins, out Error)

        /// <summary>
        /// What a meter's certificate is held to once the given variables are
        /// set - each replacing what it says, the rest kept - read as the
        /// configuration file reads it, so that what the file refuses is
        /// refused here: a fingerprint that is none, more than 16, a group of
        /// roots no mark can name, a mismatch said of a meter held to nothing.
        /// </summary>
        /// <param name="Now">What it is held to now; null for nothing.</param>
        private static Boolean TryPinsAfter(ServerPins?                          Now,
                                            IReadOnlyDictionary<String, String>  Values,
                                            String                               Where,
                                            out ServerPins?                      Pins,
                                            out String?                          Error)
        {

            var json = new JObject();

            Now?.WriteInto(json);

            static String[] ListOf(String Value)
                => Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var (variable, key) in new[] { ("CertificatePins", "certificateFingerprint"), ("RootPins", "rootFingerprint") })
            {
                if (Values.TryGetValue(variable, out var sent))
                {

                    json.Remove(key);
                    json.Remove(key + "s");

                    if (ListOf(sent) is { Length: > 0 } fingerprints)
                        json[key + "s"] = new JArray(fingerprints);

                }
            }

            if (Values.TryGetValue("RootCAs", out var group))
            {
                json.Remove("rootGroup");
                if (group.Trim().Length > 0)
                    json["rootGroup"] = group.Trim();
            }

            if (Values.TryGetValue("TrustOnFirstUse", out var learn))
            {
                json.Remove("trustOnFirstUse");
                if (!String.Equals(learn, "None", StringComparison.OrdinalIgnoreCase))
                    json["trustOnFirstUse"] = learn.ToLowerInvariant();
            }

            if (Values.TryGetValue("OnPinMismatch", out var onMismatch))
            {
                json.Remove("onMismatch");
                if (!String.Equals(onMismatch, "Refuse", StringComparison.OrdinalIgnoreCase))
                    json["onMismatch"] = onMismatch.ToLowerInvariant();
            }

            // What a mismatch comes to goes with the last pin taken away, as on
            // a page: unless it was sent, which is then refused, because it says
            // something of pins there are none of.
            else if (json["certificateFingerprint"] is null && json["certificateFingerprints"] is null &&
                     json["rootFingerprint"]        is null && json["rootFingerprints"]        is null &&
                     json["trustOnFirstUse"]        is null)
                json.Remove("onMismatch");

            return ServerPins.TryParse(json, Where, out Pins, out Error);

        }

        #endregion


        #region (private class) MeterSource

        /// <summary>
        /// What ModbusTLSClientController reads and writes of this station.
        /// </summary>
        private sealed class MeterSource(ChargingStation Station) : OCPPv2_1.IModbusTLSClientSource,
                                                                    OCPPv2_1.ISetVariablesSource
        {

            public IEnumerable<String> Variables               => [ "Identities", "Meters" ];

            public IEnumerable<String> Meters                  => [.. Station.EVSEs.Select(evse => evse.Id.ToString(CultureInfo.InvariantCulture))];

            public IEnumerable<String> MeterVariables          => [ "URL", "Unit", "ReadIdentity", "WriteIdentity", "ReadRole", "WriteRole", "State",
                                                                    .. MeterSettingVariables, .. MeterReadingVariables,
                                                                    .. MeterPinVariables, .. MeterJudgementVariables,
                                                                    .. MeterConnectionVariables, .. MeterConnectionStateVariables ];

            public IEnumerable<String> WritableMeterVariables  => [ "URL", "Unit", "ReadIdentity", "WriteIdentity", .. MeterSettingVariables, .. MeterPinVariables, .. MeterConnectionVariables ];

            public String? Value(String Variable)
                => Station.MeterControllerValue(Variable);

            public String? MeterValue(String Meter, String Variable)

                => Byte.TryParse(Meter, NumberStyles.None, CultureInfo.InvariantCulture, out var evse) &&
                   Station.EVSEs.Any(candidate => candidate.Id == evse)
                       ? Station.MeterValue(evse, Variable)
                       : null;

            public async Task<IReadOnlyList<OCPPv2_1.SetVariableResult>> SetVariablesAsync(IReadOnlyList<OCPPv2_1.SetVariableEntry>  Entries,
                                                                                           OCPPv2_1.DataConsistencyModel             DataConsistencyModel,
                                                                                           CancellationToken                         CancellationToken)
            {

                var results = new OCPPv2_1.SetVariableResult[Entries.Count];

                OCPPv2_1.SetVariableResult Result(Int32 Index, OCPPv2_1.SetVariableStatus Status, String? ReasonCode = null, String? AdditionalInfo = null)

                    => results[Index] = new (
                                            AttributeStatus:      Status,
                                            Component:            Entries[Index].Data.Component,
                                            Variable:             Entries[Index].Data.Variable,
                                            AttributeType:        Entries[Index].Variable.Attributes?.Type ?? OCPPv2_1.AttributeTypes.Actual,
                                            AttributeStatusInfo:  ReasonCode is not null ? new OCPPv2_1.StatusInfo(ReasonCode, AdditionalInfo) : null
                                        );

                // Every meter of the request is checked before any is changed:
                // a request either changes every meter it names, or none.
                var changes  = new List<(Byte EVSE, MeterConfiguration? Changed, (String Connection, ServerPins? Pins)? ConnectionPins, MeterConnectionPlan? ConnectionPlan, Boolean OfTheEntry, Int32[] Indices)>();
                var refused  = false;

                foreach (var group in Enumerable.Range(0, Entries.Count).GroupBy(index => (Entries[index].Component as OCPPv2_1.ModbusTLSClientController)?.Meter))
                {

                    var indices = group.ToArray();

                    if (group.Key is null ||
                        !Byte.TryParse(group.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var evse) ||
                        !Station.EVSEs.Any(candidate => candidate.Id == evse))
                    {
                        foreach (var index in indices)
                            Result(index, OCPPv2_1.SetVariableStatus.UnknownComponent, "NotFound", $"This station has no EVSE '{group.Key}' whose meter could be read.");
                        refused = true;
                        continue;
                    }

                    var values = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);

                    foreach (var index in indices)
                    {

                        var name  = Entries[index].Variable.Name;
                        var value = Entries[index].Data.AttributeValue ?? "";

                        if (!OCPPv2_1.ModbusTLSClientController.TryCheck(name, value, out var refusal))
                        {
                            Result(index, OCPPv2_1.SetVariableStatus.Rejected, refusal.ReasonCode, refusal.AdditionalInfo);
                            refused = true;
                        }

                        else
                            values[name] = value;

                    }

                    if (values.Count < indices.Length)
                        continue;

                    if (!Station.TrySetMeterVariables(evse, values, out var changed, out var connectionPins, out var connectionPlan, out var error))
                    {
                        foreach (var index in indices)
                            Result(index, OCPPv2_1.SetVariableStatus.Rejected, "InvalidValue", error);
                        refused = true;
                        continue;
                    }

                    // The meter's entry is written unless all that changed is
                    // of the connection it is read over: its pins, and how it
                    // signs in there.
                    changes.Add((evse,
                                 changed,
                                 connectionPins,
                                 connectionPlan,
                                 values.Keys.Any(name => !MeterPinVariables.       Contains(name, StringComparer.OrdinalIgnoreCase) &&
                                                         !MeterConnectionVariables.Contains(name, StringComparer.OrdinalIgnoreCase)) ||
                                 (MeterPinVariables.Any(values.ContainsKey) && changed?.Endpoint.Over is null),
                                 indices));

                }

                if (!refused)
                {

                    var origin        = protocols.WWCP.Node.ChangeOrigin.OCPP("CSMS");
                    var readOverThen  = Station.URLsTheMetersAreReadOver();

                    foreach (var (evse, changed, connectionPins, connectionPlan, ofTheEntry, indices) in changes)
                    {

                        var success   = true;
                        var notSaved  = false;
                        String? error = null;

                        if (connectionPlan is not null)
                            success = Station.TryMakeMeterConnection(connectionPlan, origin, out error, out notSaved);

                        if (success && connectionPins is { } held)
                            success = Station.Connections.TrySetPins(held.Connection, held.Pins, out error, out notSaved, origin);

                        if (success && ofTheEntry)
                            (success, error, notSaved) = await Station.UpdateMeterConfiguration(
                                                                   changed?.ToCompleteJSON() ?? new JObject(new JProperty("evse", evse)),
                                                                   CancellationToken,
                                                                   origin
                                                               );

                        foreach (var index in indices)
                            if (success)
                                Result(index, OCPPv2_1.SetVariableStatus.Accepted);
                            else
                                Result(index, OCPPv2_1.SetVariableStatus.Rejected, notSaved ? "InternalError" : "InvalidValue", error);

                    }

                    // A connection no meter is read over any more is switched
                    // off, and kept (G8).
                    Station.SwitchOffWhatNoMeterIsReadOver(readOverThen, origin);

                }

                for (var index = 0; index < Entries.Count; index++)
                    results[index] ??= Result(index, OCPPv2_1.SetVariableStatus.Rejected, "NotApplied", "Another setting of this request was refused, and none of it was changed.");

                return results;

            }

        }

        #endregion

    }

}
