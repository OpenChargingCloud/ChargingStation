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

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.ChargingStation.Configuration
{

    /// <summary>
    /// Whether this charging station is in service as a whole.
    /// </summary>
    /// <remarks>
    /// A section of its own and not a switch turned at every EVSE: taken into
    /// service again, the station has those EVSEs out of service that were so
    /// by themselves. Each EVSE has its own switch beside what else it is, in
    /// "evses".
    /// </remarks>
    /// <param name="Operative">Whether it is in service.</param>
    public sealed record AvailabilityConfiguration(Boolean Operative = true)
    {

        #region Data

        /// <summary>
        /// The name of this section in the configuration file.
        /// </summary>
        public const String  SectionName  = "availability";

        #endregion


        #region (static) TryParse(JSON, out Configuration, out Error)

        /// <summary>
        /// The availability section of the configuration file. A station is in
        /// service where it says nothing.
        /// </summary>
        public static Boolean TryParse(JObject                                             JSON,
                                       [NotNullWhen(true)]  out AvailabilityConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?                    Error)
        {

            Configuration  = null;
            Error          = null;

            var token = JSON["operative"];

            if (token is not null && token.Type != JTokenType.Null && token.Type != JTokenType.Boolean)
            {
                Error = $"'{SectionName}.operative' is true or false.";
                return false;
            }

            Configuration = new AvailabilityConfiguration(token?.Value<Boolean?>() ?? true);
            return true;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The section as the file keeps it.
        /// </summary>
        public JObject ToJSON()

            => new (
                   new JProperty("operative", Operative)
               );

        #endregion

    }

}
