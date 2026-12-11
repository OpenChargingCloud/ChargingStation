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

using cloud.charging.open.protocols.OCPP.Node;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// QueryModbus (white paper "QueryModbus", Whitepapers/SecureModbus/QueryModbus.md)
    /// at a charging station, as every node answers it (OCPPServingNode.MeterQueries.cs
    /// in WWCP_OCPP_Node): the meter asked is named by its EVSE, or by its id,
    /// which is the EVSE's number.
    /// </summary>
    /// <remarks>
    /// While a transaction runs at the EVSE, the station checks the role of a
    /// write as well, as Achim decided on 2026-12-06: a write goes only with a
    /// certificate whose SunSpec role may write over Modbus/TLS, and only with
    /// the configured credentials over a WebSocket or SSH.
    /// </remarks>
    public partial class ChargingStation
    {

        #region (protected override) TryResolveModbusQuery(Query, out Resolved, out MeterId, out Refused)

        /// <summary>
        /// A meter named by its id is the meter of an EVSE here: its id is the
        /// EVSE's number, as the meters' variables and keys name it (white
        /// paper "Secure Modbus", section 9.7.3).
        /// </summary>
        protected override Boolean TryResolveModbusQuery(ModbusQuery                                   Query,
                                                         out ModbusQuery                               Resolved,
                                                         out String                                    MeterId,
                                                         [NotNullWhen(false)] out ModbusQueryResult?   Refused)
        {

            Resolved  = Query;
            MeterId   = "";
            Refused   = null;

            if (Query.Meter is String meterId)
            {

                if (Query.EVSE is not null)
                {
                    Refused = ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, "Either an EVSE or a meter is to be named, not both.", Query.EVSE);
                    return false;
                }

                if (!Byte.TryParse(meterId, NumberStyles.None, CultureInfo.InvariantCulture, out var ofEVSE) ||
                    !EVSEs.Any(evse => evse.Id == ofEVSE))
                {
                    Refused = ModbusQueryResult.Rejected(ModbusQueryRefusals.NoMeter,
                                                         $"This station reads no meter '{meterId}': its meters are named by the numbers of their EVSEs, {String.Join(", ", EVSEs.Select(evse => evse.Id))}.");
                    return false;
                }

                Query = Query with { EVSE = ofEVSE, Meter = null };

            }

            if (Query.EVSE is null)
            {
                Refused = ModbusQueryResult.Rejected(ModbusQueryRefusals.InvalidRequest, "Either an EVSE or a meter is to be named.");
                return false;
            }

            if (Query.EVSE > Byte.MaxValue || !EVSEs.Any(evse => evse.Id == Query.EVSE))
            {
                Refused = ModbusQueryResult.Rejected(ModbusQueryRefusals.UnknownEVSE,
                                                     $"This station has no EVSE {Query.EVSE}; it has {String.Join(", ", EVSEs.Select(evse => evse.Id))}.",
                                                     Query.EVSE);
                return false;
            }

            Resolved  = Query;
            MeterId   = MeterIdOf((Byte) Query.EVSE.Value);

            return true;

        }

        #endregion

        #region (protected override) WhyAWriteNeedsAWriter(Id)

        /// <summary>
        /// While a transaction runs at the EVSE.
        /// </summary>
        protected override String? WhyAWriteNeedsAWriter(String Id)

            => EVSEOfMeter(Id) is Byte evse && Transactions.RunningAt(evse) is not null
                   ? $"A transaction runs at {V2GLabelOf(evse)}"
                   : null;

        #endregion

    }

}
