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

using org.GraphDefined.Vanaheimr.CLI;

using cloud.charging.open.protocols.WWCP.Node.Web;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Web;

#endregion

namespace cloud.charging.open.ChargingStation.CommandLine
{

    /// <summary>
    /// metervalues: what the owner of a transaction is told of the meter
    /// while the transaction runs - how often, and which measurands.
    /// </summary>
    /// <remarks>
    /// The setting the page of the meters shows, at the permission it asks
    /// for: "meters:read" to see it, "meters:edit" to change it. Over OCPP
    /// it is MeterValueSampleInterval and MeterValuesSampledData (1.6), and
    /// SampledDataCtrlr's TxUpdatedInterval and TxUpdatedMeasurands (2.1).
    /// </remarks>
    public class MeterValuesCommand(StationCLI CLI) : ACLICommand<StationCLI>(CLI),
                                                       ICLICommand
    {

        #region Data

        /// <summary>
        /// What is typed: "metervalues".
        /// </summary>
        public static readonly String CommandName = nameof(MeterValuesCommand)[..^7].ToLowerInvariant();

        /// <summary>
        /// How it is used.
        /// </summary>
        public static readonly String Usage = $"Usage: {CommandName} [interval <seconds> | measurands <measurand>[,<measurand>...]]";

        #endregion

        #region Suggest(Arguments)

        public override IEnumerable<SuggestionResponse> Suggest(String[] Arguments)

            => CommandName.StartsWith(Arguments[0], StringComparison.OrdinalIgnoreCase)
                   ? [ SuggestionResponse.CommandCompleted(CommandName) ]
                   : [];

        #endregion

        #region Execute(Arguments, CancellationToken)

        public override Task<String[]> Execute(String[]           Arguments,
                                               CancellationToken  CancellationToken)
        {

            if (Arguments.Length == 1)
            {

                if (!cli.MayDo(Permission.Read(StationAccess.Meters), CommandName, out var notShown))
                    return Task.FromResult<String[]>([ notShown ]);

                return Task.FromResult(Said());

            }

            if (Arguments.Length != 3 ||
                !(String.Equals(Arguments[1], "interval",   StringComparison.OrdinalIgnoreCase) ||
                  String.Equals(Arguments[1], "measurands", StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult<String[]>([ Usage ]);
            }

            if (!cli.MayDo(Permission.Edit(StationAccess.Meters), CommandName, out var refused))
                return Task.FromResult<String[]>([ refused ]);

            if (!cli.Station.TryUpdateMeterValues(new JObject(new JProperty(Arguments[1].ToLowerInvariant(), Arguments[2])), out var error, out _))
                return Task.FromResult<String[]>([ error ]);

            return Task.FromResult(Said());

        }

        #endregion

        #region (private) Said()

        private String[] Said()

            => [
                   cli.Station.MeterValuesInterval_s == 0
                       ? "interval:    0 - no meter values between the start and the end of a transaction"
                       : $"interval:    {cli.Station.MeterValuesInterval_s} s",
                   $"measurands:  {String.Join(",", cli.Station.MeterValuesMeasurands)}",
                   $"supported:   {String.Join(",", MeterValuesConfiguration.SupportedMeasurands)}"
               ];

        #endregion

        #region Help()

        public override String Help()
            => $"{CommandName} [interval <seconds> | measurands <list>] - what the owner of a transaction is told of the meter while it runs";

        #endregion

    }

}
