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

using cloud.charging.open.protocols.WWCP.Node.Certificates;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Meters;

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
        /// EVSE it was built with, and the one without a name.
        /// </summary>
        /// <remarks>
        /// The node is built anew whenever the EVSEs change, so its instances
        /// follow them.
        /// </remarks>
        private void AttachTheMeterComponents(OCPPv2_1.CS.TestChargingStationNode Node)
        {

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
                                               : MeterOf(EVSE)?.StatusJSON().Value<String>("state") ?? "notStarted",
                       _                => null
                   };

        }

        /// <summary>
        /// Where a meter is read, as a URL: mbaps:// for Modbus/TLS, or the
        /// connection it is read over - without a password somebody wrote into it.
        /// </summary>
        private static String URLOf(MeterEndpoint Endpoint)

            => Endpoint.Over is not null
                   ? Regex.Replace(Endpoint.Over.ToString(), "^([A-Za-z][A-Za-z0-9+.-]*://[^/@:]*):[^/@]*@", "$1@")
                   : $"mbaps://{Endpoint.Server}";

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
        private Boolean TrySetMeterVariables(Byte                                EVSE,
                                             IReadOnlyDictionary<String, String>  Values,
                                             out MeterConfiguration?             Changed,
                                             out String?                         Error)
        {

            var meter = metersFile.MeterOf(EVSE);
            var where = $"{nameof(OCPPv2_1.ModbusTLSClientController)}[{EVSE}]";

            Changed   = meter;
            Error     = null;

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

                    if (!TryLoadIdentity(entry, out var identity))
                        return Fail($"The TLS identity '{entry.Label}' carries no SunSpec role a meter knows, or has no private key, so a meter would not let it {what}.", out Error);

                    identity.Dispose();

                }

                Changed = name == "ReadIdentity"
                              ? Changed! with { ReadIdentity  = id.Length > 0 ? id : null }
                              : Changed! with { WriteIdentity = id.Length > 0 ? id : null };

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


        #region (private class) MeterSource

        /// <summary>
        /// What ModbusTLSClientController reads and writes of this station.
        /// </summary>
        private sealed class MeterSource(ChargingStation Station) : OCPPv2_1.IModbusTLSClientSource,
                                                                    OCPPv2_1.ISetVariablesSource
        {

            public IEnumerable<String> Variables               => [ "Identities", "Meters" ];

            public IEnumerable<String> Meters                  => [.. Station.EVSEs.Select(evse => evse.Id.ToString(CultureInfo.InvariantCulture))];

            public IEnumerable<String> MeterVariables          => [ "URL", "Unit", "ReadIdentity", "WriteIdentity", "ReadRole", "WriteRole", "State" ];

            public IEnumerable<String> WritableMeterVariables  => [ "URL", "Unit", "ReadIdentity", "WriteIdentity" ];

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
                var changes  = new List<(Byte EVSE, MeterConfiguration? Changed, Int32[] Indices)>();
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

                    if (!Station.TrySetMeterVariables(evse, values, out var changed, out var error))
                    {
                        foreach (var index in indices)
                            Result(index, OCPPv2_1.SetVariableStatus.Rejected, "InvalidValue", error);
                        refused = true;
                        continue;
                    }

                    changes.Add((evse, changed, indices));

                }

                if (!refused)
                {
                    foreach (var (evse, changed, indices) in changes)
                    {

                        var (success, error, notSaved) = await Station.UpdateMeterConfiguration(
                                                                   changed?.ToJSON() ?? new JObject(new JProperty("evse", evse)),
                                                                   CancellationToken
                                                               );

                        foreach (var index in indices)
                            if (success)
                                Result(index, OCPPv2_1.SetVariableStatus.Accepted);
                            else
                                Result(index, OCPPv2_1.SetVariableStatus.Rejected, notSaved ? "InternalError" : "InvalidValue", error);

                    }
                }

                for (var index = 0; index < Entries.Count; index++)
                    results[index] ??= Result(index, OCPPv2_1.SetVariableStatus.Rejected, "NotApplied", "Another setting of this request was refused, and none of it was changed.");

                return results;

            }

        }

        #endregion

    }

}
