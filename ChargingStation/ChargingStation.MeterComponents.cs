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

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

using cloud.charging.open.ChargingStation.Configuration;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The meters of this station in its OCPP 2.1 Device Model, as every node
    /// shows its meters (OCPPServingNode.MeterComponents.cs in WWCP_OCPP_Node):
    /// ModbusTLSClientController, an instance for each EVSE - its meter's id
    /// is its number - and one without a name for the TLS identities there
    /// are to be shown; and the keys "meters.&lt;n&gt;.*" of OCPP 1.6.
    /// </summary>
    /// <remarks>
    /// What a CSMS writes there is a change to the "meters" section, as the
    /// page makes it: written into the configuration file, and the meter read
    /// anew where it is read another way now.
    /// </remarks>
    public partial class ChargingStation
    {

        #region (protected override) SaveMeterSettingsAsync(Id, Settings, Origin, CancellationToken)

        /// <summary>
        /// A meter as a CSMS set it is saved as the page saves the entry of an
        /// EVSE's meter: with the tariff and the EVSE id the entry has, and
        /// saying what it is read for and how long a reading counts, so that
        /// they are set.
        /// </summary>
        protected override Task<(Boolean Success, String? Error, Boolean NotSaved)> SaveMeterSettingsAsync(String             Id,
                                                                                                          MeterSettings?     Settings,
                                                                                                          String             Origin,
                                                                                                          CancellationToken  CancellationToken)
        {

            if (EVSEOfMeter(Id) is not Byte evse)
                return Task.FromResult<(Boolean, String?, Boolean)>((false, $"'{Id}' is the number of no EVSE of this station.", false));

            var entry = metersFile.MeterOf(evse);

            return UpdateMeterConfiguration(
                       Settings is null
                           ? new JObject(new JProperty("evse", evse))
                           : new MeterConfiguration(evse,
                                                    Settings.Endpoint,
                                                    Settings.Pins,
                                                    Settings.ReadIdentity,
                                                    Settings.WriteIdentity,
                                                    entry?.TariffText,
                                                    entry?.EVSEId,
                                                    Settings.Purpose,
                                                    Settings.ReadingTimeout).ToCompleteJSON(),
                       CancellationToken,
                       Origin
                   );

        }

        #endregion

    }

}
