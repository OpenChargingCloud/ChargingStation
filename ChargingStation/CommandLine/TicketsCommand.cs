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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.CLI;

using cloud.charging.open.protocols.WWCP.Node.Web;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Web;

#endregion

namespace cloud.charging.open.ChargingStation.CommandLine
{

    /// <summary>
    /// tickets: what this station holds of the EMSPs' charging tickets, to
    /// start a charge on one by itself - the ticket issuers and the status
    /// list of each EMSP, its clock floor, the tickets it started on, who it
    /// is to a ticket - and what it takes of each EMSP's tickets at the most.
    /// </summary>
    /// <remarks>
    /// What the page of the tickets shows, at the permission it asks for:
    /// "tickets:read" to see it, "tickets:edit" to change the limits. The
    /// issuers and the status lists are the CSMS's to give, over OCPP 2.1.
    /// </remarks>
    public class TicketsCommand(StationCLI CLI) : ACLICommand<StationCLI>(CLI),
                                                   ICLICommand
    {

        #region Data

        /// <summary>
        /// What is typed: "tickets".
        /// </summary>
        public static readonly String CommandName = nameof(TicketsCommand)[..^7].ToLowerInvariant();

        /// <summary>
        /// How it is used.
        /// </summary>
        public static readonly String Usage = $"Usage: {CommandName} [limit <emsp|*> (kW=<n> | minutes=<n> | kWh=<n>)... | limit <emsp|*> remove]";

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

                if (!cli.MayDo(Permission.Read(StationAccess.Tickets), CommandName, out var notShown))
                    return Task.FromResult<String[]>([ notShown ]);

                return Task.FromResult(Said());

            }

            if (Arguments.Length < 4 || !String.Equals(Arguments[1], "limit", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<String[]>([ Usage ]);

            if (!cli.MayDo(Permission.Edit(StationAccess.Tickets), CommandName, out var refused))
                return Task.FromResult<String[]>([ refused ]);

            var emsp    = Arguments[2].Trim().ToUpperInvariant();
            var limits  = cli.Station.TicketsConfiguration.ToJSON()["limits"] as JObject ?? new JObject();

            if (Arguments.Length == 4 && String.Equals(Arguments[3], "remove", StringComparison.OrdinalIgnoreCase))
                limits.Remove(emsp);

            else
            {

                var entry = new JObject();

                foreach (var argument in Arguments.Skip(3))
                {

                    var pair  = argument.Split('=', 2, StringSplitOptions.TrimEntries);
                    var name  = pair[0].ToLowerInvariant() switch {
                                    "kw"       => "kW",
                                    "minutes"  => "minutes",
                                    "kwh"      => "kWh",
                                    _          => null
                                };

                    if (pair.Length != 2 || name is null)
                        return Task.FromResult<String[]>([ Usage ]);

                    entry[name] = pair[1];

                }

                limits[emsp] = entry;

            }

            if (!cli.Station.TryUpdateTickets(new JObject(new JProperty("limits", limits)), out var error, out _))
                return Task.FromResult<String[]>([ error ]);

            return Task.FromResult(Said());

        }

        #endregion

        #region (private) Said()

        private String[] Said()
        {

            var station  = cli.Station;
            var now      = station.TicketTime;
            var lines    = new List<String>();

            lines.Add(station.WhyNoTickets is String why
                          ? $"starts:      no ticket by itself - {why}"
                          : $"starts:      tickets by itself, as {station.CPO}{(station.Country is null ? "" : $" in {station.Country}")}");

            foreach (var evse in station.EVSEs)
                lines.Add($"EVSE {evse.Id}:      {evse.EVSEId ?? "no evseId"}{(evse.PowerTypes.Count == 0 ? "" : $", {String.Join(",", evse.PowerTypes)}")}");

            lines.Add($"clock floor: {(station.TicketClockFloor is DateTimeOffset floor ? $"{floor:yyyy-MM-dd HH:mm:ss} UTC" : "none - no status list was ever taken")}");
            lines.Add($"started on:  {station.Tickets.StartedOn(now)} ticket(s) not over yet");

            var configured = station.TicketsConfiguration.Limits;

            if (configured is null || configured.Count == 0)
                lines.Add("limits:      none - a ticket is held to what it says");
            else
                foreach (var (emsp, limits) in configured.OrderBy(entry => entry.Key == TicketsConfiguration.AnyEMSP ? 0 : 1).
                                                          ThenBy (entry => entry.Key, StringComparer.Ordinal))
                    lines.Add($"limits:      {emsp}: {limits}");

            var emsps = station.Tickets.EMSPs;

            if (emsps.Count == 0)
                lines.Add("EMSPs:       none - the CSMS gave no ticket issuers");

            foreach (var emsp in emsps)
            {

                var issuers  = station.Tickets.IssuersOf(emsp);
                var list     = station.Tickets.StatusListOf(emsp);

                lines.Add($"{emsp}:");

                if (issuers.Count == 0)
                    lines.Add("  issuers:   none - no ticket of it is believed");

                foreach (var issuer in issuers)
                    lines.Add($"  issuer:    {issuer.Certificate.Algorithm.Name} {issuer.Certificate.Fingerprint}, " +
                              $"until {issuer.Certificate.NotAfter.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
                              (issuer.Certificate.IsValid(now) ? "" : " - over"));

                lines.Add(list is null
                              ? "  status:    no list"
                              : $"  status:    signed {list.IssuedAt:yyyy-MM-dd HH:mm:ss} UTC, believed until {list.NotAfter:yyyy-MM-dd HH:mm:ss} UTC" +
                                (now >= list.NotAfter ? " - over" : "") +
                                $", {list.Revoked.Count} taken back");

            }

            return [.. lines];

        }

        #endregion

        #region Help()

        public override String Help()
            => $"{CommandName} [limit <emsp|*> kW=<n> minutes=<n> kWh=<n> | limit <emsp|*> remove] - the charging tickets this station starts on by itself";

        #endregion

    }

}
