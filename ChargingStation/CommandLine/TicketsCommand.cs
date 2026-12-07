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
    /// "tickets:read" to see it, "tickets:edit" to change the limits, to make
    /// a new station key and to ask the CSMS for its certificate. The issuers
    /// and the status lists are the CSMS's to give, over OCPP 2.1.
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
        public static readonly String Usage = $"Usage: {CommandName} [limit <emsp|*> (kW=<n> | minutes=<n> | kWh=<n>)... | limit <emsp|*> remove | key [new | certify]]";

        #endregion

        #region Suggest(Arguments)

        public override IEnumerable<SuggestionResponse> Suggest(String[] Arguments)

            => CommandName.StartsWith(Arguments[0], StringComparison.OrdinalIgnoreCase)
                   ? [ SuggestionResponse.CommandCompleted(CommandName) ]
                   : [];

        #endregion

        #region Execute(Arguments, CancellationToken)

        public override async Task<String[]> Execute(String[]           Arguments,
                                                     CancellationToken  CancellationToken)
        {

            if (Arguments.Length >= 2 && String.Equals(Arguments[1], "key", StringComparison.OrdinalIgnoreCase))
                return await StationKey(Arguments);

            return ExecuteLimits(Arguments);

        }

        private String[] ExecuteLimits(String[] Arguments)
        {

            if (Arguments.Length == 1)
            {

                if (!cli.MayDo(Permission.Read(StationAccess.Tickets), CommandName, out var notShown))
                    return [ notShown ];

                return Said();

            }

            if (Arguments.Length < 4 || !String.Equals(Arguments[1], "limit", StringComparison.OrdinalIgnoreCase))
                return [ Usage ];

            if (!cli.MayDo(Permission.Edit(StationAccess.Tickets), CommandName, out var refused))
                return [ refused ];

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
                        return [ Usage ];

                    entry[name] = pair[1];

                }

                limits[emsp] = entry;

            }

            if (!cli.Station.TryUpdateTickets(new JObject(new JProperty("limits", limits)), out var error, out _))
                return [ error ];

            return Said();

        }

        #endregion

        #region (private) StationKey(Arguments)

        /// <summary>
        /// tickets key: the station key; "new" makes a new one, "certify" asks
        /// the CSMS for its certificate.
        /// </summary>
        private async Task<String[]> StationKey(String[] Arguments)
        {

            if (Arguments.Length > 3)
                return [ Usage ];

            var who = $"'{cli.Caller.Account?.Id.ToString() ?? "console"}' asked for it on the console";

            if (Arguments.Length == 2)
            {

                if (!cli.MayDo(Permission.Read(StationAccess.Tickets), CommandName, out var notShown))
                    return [ notShown ];

                return StationKeySaid();

            }

            if (!cli.MayDo(Permission.Edit(StationAccess.Tickets), CommandName, out var refused))
                return [ refused ];

            switch (Arguments[2].ToLowerInvariant())
            {

                case "new":
                    var (_, made) = await cli.Station.NewStationKey(who);
                    return [ made, .. StationKeySaid() ];

                case "certify":
                    var (_, asked) = await cli.Station.AskForAStationKeyCertificate(who);
                    return [ asked, .. StationKeySaid() ];

                default:
                    return [ Usage ];

            }

        }

        private String[] StationKeySaid()
        {

            var json   = cli.Station.StationKeyJSON();
            var lines  = new List<String>();

            if (json["keyId"]?.Value<String>() is String keyId)
            {

                lines.Add($"station key: {keyId}, {json["algorithm"]}, SHA-256 of its public key {json["fingerprint"]}");
                lines.Add($"subject:     {json["subject"]}");

                lines.Add(json["certified"]?.Value<Boolean>() == true
                              ? $"certified:   by '{json["issuer"]}' until {json["notAfter"]}"
                              : "certified:   no - the challenge to an app is signed without a certificate");

            }

            else
                lines.Add("station key: none");

            if (json["askedAt"]?.Value<String>() is String askedAt)
                lines.Add($"asked:       {askedAt} over {json["askedOver"]}");

            if (json["warning"]?.Value<String>() is String warning)
                lines.Add($"warning:     {warning}");

            return [.. lines];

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
            => $"{CommandName} [limit <emsp|*> kW=<n> minutes=<n> kWh=<n> | limit <emsp|*> remove | key [new | certify]] - the charging tickets this station starts on by itself, and the station key its challenge to an app is signed with";

        #endregion

    }

}
