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

using cloud.charging.open.ChargingStation.Web;

#endregion

namespace cloud.charging.open.ChargingStation.CommandLine
{

    /// <summary>
    /// operator: who runs this station - its name, the language of the
    /// display, its party id and the country it stands in -, its logo and the
    /// e-mobility providers it knows; "operator set" changes the first four.
    /// </summary>
    /// <remarks>
    /// What the operator page shows, at the permission it asks for:
    /// "operator:read" to see it, "operator:edit" to change it. A value with a
    /// blank in it is typed in double quotes, the name and all:
    /// "name=GraphDefined GmbH".
    /// </remarks>
    public class OperatorCommand(StationCLI CLI) : ACLICommand<StationCLI>(CLI),
                                                    ICLICommand
    {

        #region Data

        /// <summary>
        /// What is typed: "operator".
        /// </summary>
        public static readonly String CommandName = nameof(OperatorCommand)[..^7].ToLowerInvariant();

        /// <summary>
        /// How it is used.
        /// </summary>
        public static readonly String Usage = $"Usage: {CommandName} [set (name=<text> | language=<tag> | partyId=<DE*GEF> | country=<DE> | stationId=<DE*GEF*S2>)...] - an empty value takes one away";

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

                if (!cli.MayDo(Permission.Read(StationAccess.Operator), CommandName, out var notShown))
                    return Task.FromResult<String[]>([ notShown ]);

                return Task.FromResult(Said());

            }

            if (Arguments.Length < 3 || !String.Equals(Arguments[1], "set", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<String[]>([ Usage ]);

            if (!cli.MayDo(Permission.Edit(StationAccess.Operator), CommandName, out var refused))
                return Task.FromResult<String[]>([ refused ]);

            var changes = new JObject();

            foreach (var argument in Arguments.Skip(2))
            {

                var pair  = argument.Split('=', 2);
                var name  = ChargingStation.EditableOperatorFields.FirstOrDefault(field => String.Equals(field, pair[0].Trim(), StringComparison.OrdinalIgnoreCase));

                if (pair.Length != 2 || name is null)
                    return Task.FromResult<String[]>([ Usage ]);

                changes[name] = pair[1].Trim().Length == 0
                                    ? JValue.CreateNull()
                                    : pair[1];

            }

            if (!cli.Station.TryUpdateOperator(changes, out var error, out _))
                return Task.FromResult<String[]>([ error ]);

            return Task.FromResult(Said());

        }

        #endregion

        #region (private) Said()

        private String[] Said()
        {

            var station   = cli.Station;
            var current   = station.Operator;
            var shown     = station.OperatorConfigurationJSON();
            var lines     = new List<String> {
                                $"name:        {current.Name     ?? "none"}",
                                $"language:    {current.Language ?? "none"}",
                                $"partyId:     {current.PartyId  ?? "none"}",
                                $"country:     {current.Country  ?? "none"}",
                                $"stationId:   {current.StationId ?? "none"}",
                                $"logo:        {LogoSaid(shown["logo"])}"
                            };

            if (current.EMPs is null || current.EMPs.Count == 0)
                lines.Add("providers:   none");

            foreach (var provider in current.EMPs ?? [])
                lines.Add($"provider:    {provider.Id} - {provider.Name}, cards {(provider.TokenPrefixes.Count == 0 ? "none" : String.Join(",", provider.TokenPrefixes))}");

            lines.Add($"offline:     {(current.AllowsOfflineCards ? "a card starts a session while the back end cannot be asked" : "no card starts a session while the back end cannot be asked")}");

            lines.Add(station.WhyNoTickets is String why
                          ? $"tickets:     none started by itself - {why}"
                          : $"tickets:     started by itself, as {station.CPO}{(station.Country is null ? "" : $" in {station.Country}")}");

            return [.. lines];

        }

        /// <summary>
        /// A logo, in words: the file over SFTP, which wins; else what the
        /// configuration file says.
        /// </summary>
        private static String LogoSaid(JToken? Logo)

            => Logo?["file"]?.Value<String>() is String file
                   ? $"the file {file}, put up over SFTP"
                   : Logo?["embedded"]?.Value<Boolean>() == true
                         ? "a picture held in the configuration file"
                         : Logo?["url"]?.Value<String>() ?? "none";

        #endregion

        #region Help()

        public override String Help()
            => $"{CommandName} [set name=<text> language=<tag> partyId=<DE*GEF> country=<DE> stationId=<DE*GEF*S2>] - who runs this station; \"name=A B\" in double quotes, an empty value takes one away";

        #endregion

    }

}
