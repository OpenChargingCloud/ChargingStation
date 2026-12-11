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

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

using cloud.charging.open.ChargingStation.EVSEs;

#endregion

namespace cloud.charging.open.ChargingStation.Configuration
{

    /// <summary>
    /// What the operator of this station takes of an EMSP's charging tickets at
    /// the most, when the station starts a charge on one by itself (white
    /// paper "Charging Tickets", section 10.8, step 5).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>{ "limits": { "*": { "kW": 22, "minutes": 120, "kWh": 40 }, "DE*GDF": { "kWh": 20 } } }</c>:
    /// by EMSP, as its party, and "*" for every EMSP that has no entry of its
    /// own. Each value is optional; a ticket's own limits are narrowed to
    /// these, each by itself, and a limit only one of the two has is kept.
    /// </para>
    /// <para>
    /// An EMSP's entry stands for that EMSP alone, in place of "*": an entry
    /// that limits nothing takes whatever its tickets say, where "*" would
    /// take less. Where there is neither, a ticket is held to what it says.
    /// </para>
    /// </remarks>
    /// <param name="Limits">The limits by EMSP, "*" for every other one; null where the file has no opinion.</param>
    public sealed record TicketsConfiguration(IReadOnlyDictionary<String, StationTicketLimits>? Limits = null)
    {

        #region Data

        /// <summary>
        /// The name of this section in the configuration file.
        /// </summary>
        public const String   SectionName  = "tickets";

        /// <summary>
        /// The entry for every EMSP that has none of its own.
        /// </summary>
        public const String   AnyEMSP      = "*";

        /// <summary>
        /// The most EMSPs an operator may give limits of their own.
        /// </summary>
        public const Int32    MaxEntries   = 256;

        /// <summary>
        /// The longest a limit of time may be, in minutes: a week.
        /// </summary>
        public const UInt32   MaxMinutes   = 7 * 24 * 60;

        /// <summary>
        /// The most a limit of energy may be, in kWh.
        /// </summary>
        /// <remarks>
        /// A plausibility guard, as the others are: a number typed in Wh is
        /// not a charge of forty megawatt hours.
        /// </remarks>
        public const Decimal  MaxKWh       = 10_000;

        /// <summary>
        /// The most a limit of power may be, in kW: what an EVSE may be
        /// configured for.
        /// </summary>
        public const Decimal  MaxKW        = EVSEConfig.MaxPowerLimit_kW;

        #endregion

        #region Properties

        /// <summary>
        /// Whether this section says anything at all.
        /// </summary>
        public Boolean IsEmpty
            => Limits is null;

        #endregion


        #region LimitsOf(EMSP)

        /// <summary>
        /// What the operator takes of the given EMSP's tickets at the most: its
        /// own entry, else the one of "*", else null - whatever a ticket says.
        /// </summary>
        /// <param name="EMSP">The EMSP, as its party: "DE*GDF".</param>
        public StationTicketLimits? LimitsOf(String EMSP)

            => Limits is null
                   ? null
                   : Limits.TryGetValue(EMSP.Trim().ToUpperInvariant(), out var own)
                         ? own
                         : Limits.TryGetValue(AnyEMSP, out var any)
                               ? any
                               : null;

        #endregion

        #region (static) TryParse(JSON, out Configuration, out Error)

        /// <summary>
        /// The tickets section of the configuration file:
        /// <c>{ "limits": { "*": { "kW": 22, "minutes": 120, "kWh": 40 } } }</c>.
        /// </summary>
        public static Boolean TryParse(JObject                                        JSON,
                                       [NotNullWhen(true)]  out TicketsConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?               Error)
        {

            Configuration = null;

            if (!TryParseLimits(JSON["limits"], $"{SectionName}.limits", out var limits, out Error))
                return false;

            Configuration = new TicketsConfiguration(limits);
            return true;

        }

        #endregion

        #region (static) TryParseLimits(JSON, Where, out Limits, out Error)

        /// <summary>
        /// The limits by EMSP: an object of entries, each named by the EMSP as
        /// its party - "DE*GDF", written in capitals - or "*", each with "kW",
        /// "minutes" and "kWh", every one of them optional and more than 0.
        /// Absent and null come back as null.
        /// </summary>
        /// <param name="JSON">What the file or a request says.</param>
        /// <param name="Where">Where it says it, for the error.</param>
        /// <param name="Limits">The limits by EMSP, or null.</param>
        /// <param name="Error">What is wrong with them.</param>
        public static Boolean TryParseLimits(JToken?                                             JSON,
                                             String                                              Where,
                                             out IReadOnlyDictionary<String, StationTicketLimits>?      Limits,
                                             [NotNullWhen(false)] out String?                    Error)
        {

            Limits  = null;
            Error   = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            if (JSON is not JObject entries)
            {
                Error = $"'{Where}' is an object of limits by EMSP, such as {{ \"*\": {{ \"kWh\": 40 }} }}.";
                return false;
            }

            if (entries.Count > MaxEntries)
            {
                Error = $"'{Where}' holds at most {MaxEntries} EMSPs.";
                return false;
            }

            var limits = new Dictionary<String, StationTicketLimits>(StringComparer.Ordinal);

            foreach (var entry in entries.Properties())
            {

                var emsp = entry.Name.Trim().ToUpperInvariant();

                if (emsp != AnyEMSP && !OperatorConfiguration.IsPartyId(emsp))
                {
                    Error = $"'{Where}' names each EMSP as its party, such as \"DE*GDF\", or \"*\" for every other one - not \"{entry.Name}\".";
                    return false;
                }

                if (limits.ContainsKey(emsp))
                {
                    Error = $"'{Where}' names {emsp} twice.";
                    return false;
                }

                if (entry.Value is not JObject values)
                {
                    Error = $"'{Where}.{emsp}' is an object such as {{ \"kW\": 22, \"minutes\": 120, \"kWh\": 40 }}.";
                    return false;
                }

                if (values.Properties().FirstOrDefault(value => value.Name is not ("kW" or "minutes" or "kWh")) is JProperty unknown)
                {
                    Error = $"'{Where}.{emsp}' says \"kW\", \"minutes\" and \"kWh\", and nothing else - not \"{unknown.Name}\".";
                    return false;
                }

                if (!TryParseDecimal(values["kW"],      $"{Where}.{emsp}.kW",      MaxKW,  out var kW,      out Error) ||
                    !TryParseMinutes(values["minutes"], $"{Where}.{emsp}.minutes",         out var minutes, out Error) ||
                    !TryParseDecimal(values["kWh"],     $"{Where}.{emsp}.kWh",     MaxKWh, out var kWh,     out Error))
                {
                    return false;
                }

                limits[emsp] = new StationTicketLimits(kW, minutes, kWh);

            }

            Limits = limits;
            return true;

        }

        #endregion

        #region (private static) TryParseDecimal(JSON, Where, Max, out Value, out Error) / TryParseMinutes(...)

        /// <summary>
        /// A number more than 0 and at most the given one: a number, or a text
        /// of one. Absent and null come back as null.
        /// </summary>
        private static Boolean TryParseDecimal(JToken?                           JSON,
                                               String                            Where,
                                               Decimal                           Max,
                                               out Decimal?                      Value,
                                               [NotNullWhen(false)] out String?  Error)
        {

            Value  = null;
            Error  = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            Decimal value;

            if (JSON.Type is JTokenType.Integer or JTokenType.Float)
                value = JSON.AsDecimal();

            else if (JSON.Type != JTokenType.String ||
                     !Decimal.TryParse(JSON.Value<String>()!.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            {
                Error = $"'{Where}' must be a number.";
                return false;
            }

            if (value <= 0 || value > Max)
            {
                Error = $"'{Where}' must be more than 0 and at most {Max.ToString(CultureInfo.InvariantCulture)}.";
                return false;
            }

            Value = value;
            return true;

        }

        /// <summary>
        /// A whole number of minutes, more than 0 and at most a week. Absent
        /// and null come back as null.
        /// </summary>
        private static Boolean TryParseMinutes(JToken?                           JSON,
                                               String                            Where,
                                               out UInt32?                       Minutes,
                                               [NotNullWhen(false)] out String?  Error)
        {

            Minutes  = null;
            Error    = null;

            if (JSON is null || JSON.Type == JTokenType.Null)
                return true;

            Int64 value;

            if (JSON.Type == JTokenType.Integer)
                value = JSON.Value<Int64>();

            else if (JSON.Type != JTokenType.String ||
                     !Int64.TryParse(JSON.Value<String>()!.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            {
                Error = $"'{Where}' must be a whole number of minutes.";
                return false;
            }

            if (value <= 0 || value > MaxMinutes)
            {
                Error = $"'{Where}' must be more than 0 and at most {MaxMinutes} minutes.";
                return false;
            }

            Minutes = (UInt32) value;
            return true;

        }

        #endregion

        #region (static) LimitsToJSON(Limits)

        /// <summary>
        /// Limits as the file keeps them - only what they say.
        /// </summary>
        public static JObject LimitsToJSON(StationTicketLimits Limits)
        {

            var json = new JObject();

            if (Limits.KW is Decimal kW)
                json.Add("kW",       kW);

            if (Limits.Minutes is UInt32 minutes)
                json.Add("minutes",  minutes);

            if (Limits.KWh is Decimal kWh)
                json.Add("kWh",      kWh);

            return json;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The section as it is written to the file - only what it has to say,
        /// "*" first.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (Limits is not null)
                json.Add("limits", new JObject(
                                       Limits.OrderBy(entry => entry.Key == AnyEMSP ? 0 : 1).
                                              ThenBy (entry => entry.Key, StringComparer.Ordinal).
                                              Select (entry => new JProperty(entry.Key, LimitsToJSON(entry.Value)))
                                   ));

            return json;

        }

        #endregion

        #region (override) ToString()

        public override String ToString()

            => Limits is null || Limits.Count == 0
                   ? "tickets held to what they say"
                   : $"tickets held to {String.Join("; ", Limits.OrderBy(entry => entry.Key == AnyEMSP ? 0 : 1).
                                                                ThenBy (entry => entry.Key, StringComparer.Ordinal).
                                                                Select (entry => $"{entry.Key}: {entry.Value}"))}";

        #endregion

    }

}
