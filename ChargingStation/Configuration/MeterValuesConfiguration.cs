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

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.ChargingStation.Configuration
{

    /// <summary>
    /// What this station tells the owner of a transaction of the meter of its
    /// EVSE while the transaction runs: how often, and which of what the
    /// meter measures (Node-Connections-Concept.md 3.6.10, round T1b).
    /// </summary>
    /// <remarks>
    /// <para>
    /// One setting of the station, whichever version of OCPP it is read or
    /// written in: MeterValueSampleInterval and MeterValuesSampledData in
    /// OCPP 1.6, TxUpdatedInterval and TxUpdatedMeasurands of
    /// SampledDataCtrlr in OCPP 2.1 - as "signatures.mode" is
    /// MessageSignatureController's Mode. A back end that changes it in one
    /// version changes what the other one reads.
    /// </para>
    /// <para>
    /// An interval of 0, the default, sends nothing between the start and the
    /// end of a transaction. The measurands are totals of all phases: what
    /// the meter of an EVSE measures, as both versions spell it.
    /// </para>
    /// <para>
    /// <b>The meter's key.</b> Whether the signed value of the meter carries
    /// the public key it is signed with: PublicKeyWithSignedMeterValue of the
    /// OCA paper "Signed Meter Values in OCPP" (v1.0, 2025-02-10), a
    /// configuration key of OCPP 1.6 and a variable of OCPPCommCtrlr in
    /// OCPP 2.1 - Never, OncePerTransaction (the default) or
    /// EveryMeterValue. The meter signs the session as a whole, and its one
    /// signed value goes with the end: the latter two say the same here.
    /// With Never, a CSMS asks for MeterPublicKey1, 2, ... in OCPP 1.6, for
    /// FiscalMetering's PublicKey at the EVSE in OCPP 2.1.
    /// </para>
    /// </remarks>
    /// <param name="Interval_s">How many seconds apart, from the start of a transaction; 0 for none; null where the file has no opinion.</param>
    /// <param name="Measurands">Which measurands each time; null where the file has no opinion.</param>
    /// <param name="PublicKey">When the signed value carries the meter's public key; null where the file has no opinion.</param>
    public sealed record MeterValuesConfiguration(UInt32?                 Interval_s  = null,
                                                  IReadOnlyList<String>?  Measurands  = null,
                                                  String?                 PublicKey   = null)
    {

        #region Data

        /// <summary>
        /// The name of this section in the configuration file.
        /// </summary>
        public const String  SectionName    = "meterValues";

        /// <summary>
        /// The longest interval, in seconds: a day.
        /// </summary>
        /// <remarks>
        /// A plausibility guard: a transaction told of once a day is told of at
        /// its start and its end anyway, and a number somebody typed in
        /// milliseconds is not a sample every eleven days.
        /// </remarks>
        public const UInt32  MaxInterval_s  = 86_400;

        /// <summary>
        /// What the meter of an EVSE measures, as OCPP 1.6 and 2.1 both spell it:
        /// the energy it counted in and out, the real power, the current, the
        /// voltage and the frequency - each for all phases together.
        /// </summary>
        public static readonly IReadOnlyList<String> SupportedMeasurands = [
            "Energy.Active.Import.Register",
            "Energy.Active.Export.Register",
            "Power.Active.Import",
            "Current.Import",
            "Voltage",
            "Frequency"
        ];

        /// <summary>
        /// The measurands where nobody said: the energy the meter counted in.
        /// </summary>
        public static readonly IReadOnlyList<String> DefaultMeasurands = [ "Energy.Active.Import.Register" ];

        /// <summary>
        /// When the signed value of the meter may carry its public key, as the
        /// OCA paper spells it.
        /// </summary>
        public static readonly IReadOnlyList<String> PublicKeyChoices = [ "Never", "OncePerTransaction", "EveryMeterValue" ];

        /// <summary>
        /// Where nobody said: once per transaction - with its one signed value.
        /// </summary>
        public const String DefaultPublicKey = "OncePerTransaction";

        #endregion

        #region Properties

        /// <summary>
        /// Whether this section says anything at all.
        /// </summary>
        public Boolean IsEmpty
            => Interval_s is null && Measurands is null && PublicKey is null;

        #endregion


        #region (static) TryParse(JSON, out Configuration, out Error)

        /// <summary>
        /// The meterValues section of the configuration file:
        /// <c>{ "interval": 60, "measurands": [ "Energy.Active.Import.Register" ], "publicKey": "Never" }</c>.
        /// </summary>
        public static Boolean TryParse(JObject                                            JSON,
                                       [NotNullWhen(true)]  out MeterValuesConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?                   Error)
        {

            Configuration = null;

            if (!TryParseInterval  (JSON["interval"],   $"{SectionName}.interval",   out var interval,   out Error) ||
                !TryParseMeasurands(JSON["measurands"], $"{SectionName}.measurands", out var measurands, out Error) ||
                !TryParsePublicKey (JSON["publicKey"],  $"{SectionName}.publicKey",  out var publicKey,  out Error))
            {
                return false;
            }

            Configuration = new MeterValuesConfiguration(interval, measurands, publicKey);
            return true;

        }

        #endregion

        #region (static) TryParseInterval(JSON, Where, out Interval_s, out Error)

        /// <summary>
        /// An interval in whole seconds, from 0 to a day: a number, or a text of
        /// one, as OCPP sends it. Absent and null come back as null.
        /// </summary>
        public static Boolean TryParseInterval(JToken?                           JSON,
                                               String                            Where,
                                               out UInt32?                       Interval_s,
                                               [NotNullWhen(false)] out String?  Error)
        {

            Interval_s  = null;
            Error       = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            Int64 value;

            if (JSON.Type == JTokenType.Integer)
                value = JSON.Value<Int64>();

            else if (JSON.Type != JTokenType.String ||
                     !Int64.TryParse(JSON.Value<String>()!.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            {
                Error = $"'{Where}' must be a whole number of seconds.";
                return false;
            }

            if (value < 0 || value > MaxInterval_s)
            {
                Error = $"'{Where}' must be from 0 to {MaxInterval_s} seconds; 0 sends no meter values between the start and the end of a transaction.";
                return false;
            }

            Interval_s = (UInt32) value;
            return true;

        }

        #endregion

        #region (static) TryParseMeasurands(JSON, Where, out Measurands, out Error)

        /// <summary>
        /// The measurands: an array, or a text of them separated by commas, as
        /// OCPP sends it - each one this station's meters measure, whatever
        /// its case, and each once. Absent and null come back as null; an
        /// empty list is a list of none.
        /// </summary>
        public static Boolean TryParseMeasurands(JToken?                                JSON,
                                                 String                                 Where,
                                                 out IReadOnlyList<String>?             Measurands,
                                                 [NotNullWhen(false)] out String?       Error)
        {

            Measurands  = null;
            Error       = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            IEnumerable<String> given;

            if (JSON is JArray array)
            {

                if (array.Any(item => item.Type != JTokenType.String))
                {
                    Error = $"'{Where}' must be a list of measurands.";
                    return false;
                }

                given = array.Select(item => item.Value<String>()!.Trim());

            }

            else if (JSON.Type == JTokenType.String)
                given = JSON.Value<String>()!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            else
            {
                Error = $"'{Where}' must be a list of measurands.";
                return false;
            }

            var measurands = new List<String>();

            foreach (var measurand in given)
            {

                if (SupportedMeasurands.FirstOrDefault(supported => String.Equals(supported, measurand, StringComparison.OrdinalIgnoreCase)) is not String known)
                {
                    Error = $"'{Where}': this station's meters do not measure \"{measurand}\"; they measure {String.Join(", ", SupportedMeasurands)}.";
                    return false;
                }

                if (!measurands.Contains(known))
                    measurands.Add(known);

            }

            Measurands = measurands;
            return true;

        }

        #endregion

        #region (static) TryParsePublicKey(JSON, Where, out PublicKey, out Error)

        /// <summary>
        /// When the signed value carries the meter's public key: one of
        /// <see cref="PublicKeyChoices"/>, whatever its case. Absent and null
        /// come back as null.
        /// </summary>
        public static Boolean TryParsePublicKey(JToken?                           JSON,
                                                String                            Where,
                                                out String?                       PublicKey,
                                                [NotNullWhen(false)] out String?  Error)
        {

            PublicKey  = null;
            Error      = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            if (JSON.Type != JTokenType.String ||
                PublicKeyChoices.FirstOrDefault(choice => String.Equals(choice, JSON.Value<String>()!.Trim(), StringComparison.OrdinalIgnoreCase)) is not String known)
            {
                Error = $"'{Where}' must be one of {String.Join(", ", PublicKeyChoices)}.";
                return false;
            }

            PublicKey = known;
            return true;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The section as it is written to the file - only what it has to say.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (Interval_s.HasValue)
                json.Add("interval",    Interval_s.Value);

            if (Measurands is not null)
                json.Add("measurands",  new JArray(Measurands));

            if (PublicKey is not null)
                json.Add("publicKey",   PublicKey);

            return json;

        }

        #endregion

        #region (override) ToString()

        public override String ToString()

            => Interval_s is null or 0
                   ? "no meter values between the start and the end of a transaction"
                   : $"{String.Join(", ", Measurands ?? DefaultMeasurands)} every {Interval_s} s during a transaction";

        #endregion

    }

}
