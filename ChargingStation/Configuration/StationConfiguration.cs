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

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation.EVSEs;
using cloud.charging.open.ChargingStation.RFID;

using WebSocketServerConfiguration = cloud.charging.open.protocols.OCPP.Node.Serving.WebSocketServerConfiguration;
using CommissioningConfiguration   = cloud.charging.open.protocols.OCPP.Node.Serving.CommissioningConfiguration;

#endregion

namespace cloud.charging.open.ChargingStation.Configuration
{

    /// <summary>
    /// Everything this charging station can be told in writing beyond what
    /// every node can: one document with one section per thing that can be
    /// configured.
    /// </summary>
    /// <remarks>
    /// One file rather than one per subject, because these settings are read
    /// together, changed together and backed up together - and because the
    /// question "what is this station configured as" should have one answer
    /// that fits on a screen instead of a directory to go through. The
    /// sections every node has - "dns", "nts" and "certificates" - are in the
    /// same file and are the node's to read; this passes them over, as the
    /// node passes over these.
    ///
    /// Every section is optional and so is every field inside it. A section
    /// that is absent is not a section set to nothing: it means the file has no
    /// opinion, and whatever the station was handed at construction stands. A
    /// station handed nothing either falls back to the system default. So the
    /// order is: system default, then what the constructor was given, then what
    /// this file says - each one only where it actually speaks.
    /// </remarks>
    /// <param name="Power">What this station may draw from the grid.</param>
    /// <param name="EVSEs">What this station is made of.</param>
    /// <param name="Calibration">The calibration certificates it runs under.</param>
    /// <param name="RFID">The card readers it has, and where they sit.</param>
    /// <param name="Operator">Whose station this is, and whose cards it recognises.</param>
    /// <param name="WebPayments">How somebody with no card and no contract pays here.</param>
    /// <param name="Display">The quiet hours the screen on the front keeps.</param>
    /// <param name="V2G">What each EVSE of this station offers a vehicle on the wire below its charging cable.</param>
    /// <param name="Meters">How the meter of each EVSE that has one read is read.</param>
    /// <param name="Nameplate">What this station tells a CSMS it is.</param>
    /// <param name="Commissioning">Whether a tool may speak OCPP to this station over its SSH server.</param>
    /// <param name="OCPPServer">Whether a CSMS or a local controller may connect to this station, and on which ports.</param>
    /// <param name="MeterValues">What the owner of a transaction is told of the meter while the transaction runs.</param>
    /// <param name="Tickets">What the operator takes of an EMSP's charging tickets at the most, when this station starts a charge on one by itself.</param>
    /// <param name="Availability">Whether this station is in service as a whole.</param>
    public sealed record StationConfiguration(PowerConfiguration?                      Power          = null,
                                              IReadOnlyList<EVSEConfig>?               EVSEs          = null,
                                              IReadOnlyList<CalibrationCertificate>?   Calibration    = null,
                                              IReadOnlyList<RFIDReaderConfig>?         RFID           = null,
                                              OperatorConfiguration?                   Operator       = null,
                                              WebPaymentsConfiguration?                WebPayments    = null,
                                              DisplayConfiguration?                    Display        = null,
                                              V2GLinksConfiguration?                   V2G            = null,
                                              MetersConfiguration?                     Meters         = null,
                                              NameplateConfiguration?                  Nameplate      = null,
                                              CommissioningConfiguration?              Commissioning  = null,
                                              WebSocketServerConfiguration?                 OCPPServer     = null,
                                              MeterValuesConfiguration?                MeterValues    = null,
                                              TicketsConfiguration?                    Tickets        = null,
                                              AvailabilityConfiguration?               Availability   = null)
    {

        #region Data

        /// <summary>
        /// The name of the section holding the EVSEs.
        /// </summary>
        public const String  EVSEsSectionName        = "evses";

        /// <summary>
        /// The name of the section holding the calibration certificates.
        /// </summary>
        public const String  CalibrationSectionName  = "calibration";

        /// <summary>
        /// The name of the section holding the RFID readers.
        /// </summary>
        public const String  RFIDSectionName         = "rfid";

        #endregion

        #region Properties

        /// <summary>
        /// Whether this document says anything at all.
        /// </summary>
        public Boolean IsEmpty
            => Power is null && EVSEs is null && Calibration is null && RFID is null &&
               Operator is null && WebPayments is null && Display is null && V2G is null && Meters is null &&
               Nameplate is null && Commissioning is null && OCPPServer is null && MeterValues is null &&
               Tickets is null && Availability is null;

        #endregion


        #region (static) TryParse(JSON, out Configuration, out Error)

        /// <summary>
        /// The whole document, or the one sentence that says what is wrong with it.
        /// </summary>
        /// <remarks>
        /// A section of the wrong kind is an error rather than a section
        /// skipped: <c>"dns": null</c> is a file that has nothing to say about
        /// DNS, but <c>"dns": "google"</c> is a file whose author believed they
        /// had configured something.
        ///
        /// Sections this station does not know are passed over without a word -
        /// the node's own among them, which the node below has read already. A
        /// file written by a newer station should still start an older one, and
        /// the file keeps them - see <see cref="WWCPConfigFile.TryReplaceSection"/>.
        /// </remarks>
        public static Boolean TryParse(JObject                                       JSON,
                                       [NotNullWhen(true)]  out StationConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?               Error)
        {

            Configuration  = null;
            Error          = null;

            #region Display

            DisplayConfiguration? display = null;

            if (JSON[DisplayConfiguration.SectionName] is JToken displayToken && displayToken.Type != JTokenType.Null)
            {

                if (displayToken is not JObject displayJSON)
                {
                    Error = $"'{DisplayConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!DisplayConfiguration.TryParse(displayJSON, out display, out Error))
                    return false;

            }

            #endregion

            #region Power

            PowerConfiguration? power = null;

            if (JSON[PowerConfiguration.SectionName] is JToken powerToken && powerToken.Type != JTokenType.Null)
            {

                if (powerToken is not JObject powerJSON)
                {
                    Error = $"'{PowerConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!PowerConfiguration.TryParse(powerJSON, out power, out Error))
                    return false;

            }

            #endregion

            #region EVSEs

            IReadOnlyList<EVSEConfig>? evses = null;

            if (JSON[EVSEsSectionName] is JToken evsesToken && evsesToken.Type != JTokenType.Null)
            {

                if (evsesToken is not JArray evsesJSON)
                {
                    Error = $"'{EVSEsSectionName}' must be an array of EVSEs.";
                    return false;
                }

                if (!EVSEConfig.TryParseList(evsesJSON, out evses, out Error))
                    return false;

            }

            #endregion

            #region Calibration

            IReadOnlyList<CalibrationCertificate>? calibration = null;

            if (JSON[CalibrationSectionName] is JToken calibrationToken && calibrationToken.Type != JTokenType.Null)
            {

                if (calibrationToken is not JArray calibrationJSON)
                {
                    Error = $"'{CalibrationSectionName}' must be an array of calibration certificates.";
                    return false;
                }

                if (!CalibrationCertificate.TryParseList(calibrationJSON, out calibration, out Error))
                    return false;

            }

            #endregion

            #region RFID

            IReadOnlyList<RFIDReaderConfig>? rfid = null;

            if (JSON[RFIDSectionName] is JToken rfidToken && rfidToken.Type != JTokenType.Null)
            {

                if (rfidToken is not JArray rfidJSON)
                {
                    Error = $"'{RFIDSectionName}' must be an array of RFID readers.";
                    return false;
                }

                if (!RFIDReaderConfig.TryParseList(rfidJSON, out rfid, out Error))
                    return false;

            }

            #endregion

            #region Operator

            OperatorConfiguration? stationOperator = null;

            if (JSON[OperatorConfiguration.SectionName] is JToken operatorToken && operatorToken.Type != JTokenType.Null)
            {

                if (operatorToken is not JObject operatorJSON)
                {
                    Error = $"'{OperatorConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!OperatorConfiguration.TryParse(operatorJSON, out stationOperator, out Error))
                    return false;

            }

            #endregion

            #region WebPayments

            WebPaymentsConfiguration? webPayments = null;

            if (JSON[WebPaymentsConfiguration.SectionName] is JToken webPaymentsToken && webPaymentsToken.Type != JTokenType.Null)
            {

                if (webPaymentsToken is not JObject webPaymentsJSON)
                {
                    Error = $"'{WebPaymentsConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!WebPaymentsConfiguration.TryParse(webPaymentsJSON, out webPayments, out Error))
                    return false;

            }

            #endregion

            #region V2G

            V2GLinksConfiguration? v2g = null;

            if (JSON[V2GConfiguration.SectionName] is JToken v2gToken && v2gToken.Type != JTokenType.Null)
            {

                if (v2gToken is not JObject v2gJSON)
                {
                    Error = $"'{V2GConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!V2GLinksConfiguration.TryParse(v2gJSON, out v2g, out Error))
                    return false;

            }

            #endregion

            #region Meters

            MetersConfiguration? meters = null;

            if (JSON[MetersConfiguration.SectionName] is JToken metersToken && metersToken.Type != JTokenType.Null &&
                !MetersConfiguration.TryParse(metersToken, out meters, out Error))
                return false;

            #endregion

            #region MeterValues

            MeterValuesConfiguration? meterValues = null;

            if (JSON[MeterValuesConfiguration.SectionName] is JToken meterValuesToken && meterValuesToken.Type != JTokenType.Null)
            {

                if (meterValuesToken is not JObject meterValuesJSON)
                {
                    Error = $"'{MeterValuesConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!MeterValuesConfiguration.TryParse(meterValuesJSON, out meterValues, out Error))
                    return false;

            }

            #endregion

            #region Tickets

            TicketsConfiguration? tickets = null;

            if (JSON[TicketsConfiguration.SectionName] is JToken ticketsToken && ticketsToken.Type != JTokenType.Null)
            {

                if (ticketsToken is not JObject ticketsJSON)
                {
                    Error = $"'{TicketsConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!TicketsConfiguration.TryParse(ticketsJSON, out tickets, out Error))
                    return false;

            }

            #endregion

            #region Availability

            AvailabilityConfiguration? availability = null;

            if (JSON[AvailabilityConfiguration.SectionName] is JToken availabilityToken && availabilityToken.Type != JTokenType.Null)
            {

                if (availabilityToken is not JObject availabilityJSON)
                {
                    Error = $"'{AvailabilityConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!AvailabilityConfiguration.TryParse(availabilityJSON, out availability, out Error))
                    return false;

            }

            #endregion

            #region Nameplate

            NameplateConfiguration? nameplate = null;

            if (JSON[NameplateConfiguration.SectionName] is JToken nameplateToken && nameplateToken.Type != JTokenType.Null)
            {

                if (nameplateToken is not JObject nameplateJSON)
                {
                    Error = $"'{NameplateConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!NameplateConfiguration.TryParse(nameplateJSON, out nameplate, out Error))
                    return false;

            }

            #endregion

            #region Commissioning

            CommissioningConfiguration? commissioning = null;

            if (JSON[CommissioningConfiguration.SectionName] is JToken commissioningToken && commissioningToken.Type != JTokenType.Null)
            {

                if (commissioningToken is not JObject commissioningJSON)
                {
                    Error = $"'{CommissioningConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!CommissioningConfiguration.TryParse(commissioningJSON, out commissioning, out Error))
                    return false;

            }

            #endregion

            #region OCPP server

            WebSocketServerConfiguration? ocppServer = null;

            if (JSON[WebSocketServerConfiguration.SectionName] is JToken ocppServerToken && ocppServerToken.Type != JTokenType.Null)
            {

                if (ocppServerToken is not JObject ocppServerJSON)
                {
                    Error = $"'{WebSocketServerConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!WebSocketServerConfiguration.TryParse(ocppServerJSON, out ocppServer, out Error, ChargingStation.ChargingStationKind.Noun))
                    return false;

            }

            #endregion

            Configuration = new StationConfiguration(power, evses, calibration, rfid, stationOperator, webPayments, display, v2g, meters, nameplate, commissioning, ocppServer, meterValues, tickets, availability);
            return true;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The document as it is written to the file.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (Power is not null)
                json.Add(PowerConfiguration.SectionName,  Power.ToJSON());

            if (Display is not null)
                json.Add(DisplayConfiguration.SectionName, Display.ToJSON());

            if (Availability is not null)
                json.Add(AvailabilityConfiguration.SectionName,  Availability.ToJSON());

            if (EVSEs is not null)
                json.Add(EVSEsSectionName,                new JArray(EVSEs.OrderBy(evse => evse.Id).
                                                                           Select (evse => evse.ToJSON())));

            if (Calibration is not null)
                json.Add(CalibrationSectionName,          new JArray(Calibration.Select(certificate => certificate.ToJSON())));

            if (RFID is not null)
                json.Add(RFIDSectionName,                 new JArray(RFID.Select(reader => reader.ToJSON())));

            if (Operator is not null)
                json.Add(OperatorConfiguration.SectionName,     Operator.ToJSON());

            if (WebPayments is not null)
                json.Add(WebPaymentsConfiguration.SectionName,  WebPayments.ToJSON());

            if (V2G is not null)
                json.Add(V2GConfiguration.SectionName,          V2G.ToJSON());

            if (Meters is not null)
                json.Add(MetersConfiguration.SectionName,       Meters.ToJSON());

            if (Nameplate is not null)
                json.Add(NameplateConfiguration.SectionName,    Nameplate.ToJSON());

            if (Commissioning is not null)
                json.Add(CommissioningConfiguration.SectionName, Commissioning.ToJSON());

            if (OCPPServer is not null)
                json.Add(WebSocketServerConfiguration.SectionName,    OCPPServer.ToJSON());

            if (MeterValues is not null)
                json.Add(MeterValuesConfiguration.SectionName,  MeterValues.ToJSON());

            if (Tickets is not null)
                json.Add(TicketsConfiguration.SectionName,      Tickets.ToJSON());

            return json;

        }

        #endregion

        #region (override) ToString()

        public override String ToString()

            => IsEmpty
                   ? "nothing configured"
                   : String.Join(", ",
                         new[] {
                             Power       is not null ? Power.ToString()                         : null,
                             EVSEs       is not null ? $"{EVSEs.Count} EVSE(s)"                 : null,
                             Calibration is not null ? $"{Calibration.Count} certificate(s)"    : null,
                             RFID        is not null ? $"{RFID.Count} RFID reader(s)"           : null,
                             Operator    is not null ? Operator.ToString()                      : null,
                             WebPayments is not null ? WebPayments.ToString()                   : null,
                             V2G         is not null ? V2G.ToString()                           : null,
                             Meters      is not null ? Meters.ToString()                        : null,
                             Nameplate    is not null ? Nameplate.ToString()                      : null,
                             Commissioning is not null ? Commissioning.ToString()                 : null,
                             OCPPServer    is not null ? OCPPServer.ToString()                    : null,
                             MeterValues   is not null ? MeterValues.ToString()                   : null,
                             Tickets       is not null ? Tickets.ToString()                       : null
                         }.Where(section => section is not null));

        #endregion

    }

}
