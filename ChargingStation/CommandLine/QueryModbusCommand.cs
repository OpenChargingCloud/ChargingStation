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

using org.GraphDefined.Vanaheimr.CLI;

using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node.Web;

using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Web;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation.CommandLine
{

    /// <summary>
    /// querymodbus: send one Modbus request to the meter of an EVSE, as the
    /// station talks to it or signed in otherwise, and say what came back -
    /// QueryModbus of the white paper "QueryModbus", as OCPP sends it.
    /// </summary>
    /// <remarks>
    /// A read at the permission that reads the meters, a write at the one that
    /// runs them, as the Meters page asks. The answer is the one OCPP gets:
    /// the outcome, the registers or the exception, whom the station showed the
    /// meter, and what it made of the meter.
    /// </remarks>
    public class QueryModbusCommand(StationCLI CLI) : ACLICommand<StationCLI>(CLI),
                                                      ICLICommand
    {

        #region Data

        /// <summary>
        /// What is typed: "querymodbus".
        /// </summary>
        public static readonly String CommandName = nameof(QueryModbusCommand)[..^7].ToLowerInvariant();

        /// <summary>
        /// How it is used.
        /// </summary>
        public static readonly String Usage
            = $"Usage: {CommandName} <evse> <function 3|4|6|16> <address> (<count> | <value> ...) [unit <n>] [as <identity> | ephemeral | none] [new] [timeout <seconds>]";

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

            if (!cli.MayDo(Permission.Read(StationAccess.Meters), CommandName, out var refused))
                return [ refused ];

            if (!TryParse(Arguments, $"cli:{cli.Caller.Account?.Id.ToString() ?? "console"}", out var query, out var error))
                return [ error, Usage ];

            if (query.Function is ModbusRequest.WriteSingleRegister or ModbusRequest.WriteMultipleRegisters &&
                !cli.MayDo(Permission.Run(StationAccess.Meters), CommandName, out refused))
                return [ refused ];

            return Lines(await cli.Station.QueryModbusAsync(query, CancellationToken));

        }

        #endregion

        #region Help()

        public override String Help()
            => $"{CommandName} <evse> <function> <address> (<count> | <value> ...) [unit <n>] [as <identity> | ephemeral | none] [new] [timeout <s>] - send one Modbus request to the meter of an EVSE and say what came back";

        #endregion


        #region (static) TryParse(Arguments, AskedBy, out Query, out Error)

        /// <summary>
        /// The words of the command as a QueryModbus; the station says whether
        /// the request makes sense, as it does for OCPP.
        /// </summary>
        public static Boolean TryParse(String[]                                                       Arguments,
                                       String                                                         AskedBy,
                                       [System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out ModbusQuery?  Query,
                                       [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out String?       Error)
        {

            Query  = null;
            Error  = null;

            var words = Arguments.Skip(1).ToArray();

            if (words.Length < 4)
            {
                Error = "Name the EVSE, the function, the first register, and the count or the values.";
                return false;
            }

            if (!UInt32.TryParse(words[0], out var evse))
            {
                Error = $"'{words[0]}' is no EVSE.";
                return false;
            }

            if (!Int64.TryParse(words[1], out var function) || !Int64.TryParse(words[2], out var address))
            {
                Error = "The function and the first register are whole numbers.";
                return false;
            }

            var numbers = new List<Int64>();
            var at      = 3;

            while (at < words.Length && Int64.TryParse(words[at], out var number))
            {
                numbers.Add(number);
                at++;
            }

            if (numbers.Count == 0)
            {
                Error = "Name the count of a read, or the values of a write.";
                return false;
            }

            Int64?                   unit           = null;
            String?                  identity       = null;
            ModbusQueryCredentials?  credentials    = null;
            var                      newConnection  = false;
            TimeSpan?                timeout        = null;

            while (at < words.Length)
            {

                var word = words[at++].ToLowerInvariant();

                switch (word)
                {

                    case "unit" when at < words.Length && Int64.TryParse(words[at], out var unitAddress):
                        unit = unitAddress;
                        at++;
                        break;

                    case "timeout" when at < words.Length && Int64.TryParse(words[at], out var seconds):
                        timeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 86400));
                        at++;
                        break;

                    case "as" when at < words.Length:
                        identity = words[at++];
                        break;

                    case "ephemeral":
                        credentials = ModbusQueryCredentials.Ephemeral;
                        break;

                    case "none":
                        credentials = ModbusQueryCredentials.None;
                        break;

                    case "new":
                        newConnection = true;
                        break;

                    default:
                        Error = $"'{words[at - 1]}' is not understood here.";
                        return false;

                }

            }

            var isRead = function is ModbusRequest.ReadHoldingRegisters or ModbusRequest.ReadInputRegisters;

            if (isRead && numbers.Count > 1)
            {
                Error = "A read takes one count.";
                return false;
            }

            Query = new ModbusQuery(evse,
                                    function,
                                    address,
                                    isRead ? numbers[0] : null,
                                    isRead ? null       : numbers,
                                    unit,
                                    identity,
                                    credentials,
                                    newConnection,
                                    timeout,
                                    AskedBy);

            return true;

        }

        #endregion

        #region (static) Lines(Result)

        /// <summary>
        /// What came of a QueryModbus, line by line.
        /// </summary>
        public static String[] Lines(ModbusQueryResult Result)
        {

            if (!Result.IsAccepted)
                return [ $"Rejected: {Result.RejectedWith} - {Result.Error}" ];

            var lines = new List<String> {
                            $"{Result.Outcome} after {(Int64) (Result.Runtime ?? TimeSpan.Zero).TotalMilliseconds} ms, " +
                            $"over a {Result.Connection?.ToLowerInvariant()} connection to {Result.URL} (unit {Result.Unit})."
                        };

            if (Result.Registers is { } registers)
                lines.AddRange(registers.Select((value, index) => $"  {Result.Address + index,5}  {value,5}  0x{value:X4}"));

            if (Result.Exception is String exception)
                lines.Add($"  Modbus exception {Result.ExceptionCode}: {exception}");

            lines.Add($"  request  {Result.RequestPDU}");

            if (Result.ResponsePDU is String response)
                lines.Add($"  response {response}");

            if (Result.SignedInAs is ModbusQueryClient client)
                lines.Add($"  signed in {client.Credentials.ToLowerInvariant()}, {client.Method}" +
                          (client.Login       is String login       ? $" as '{login}'"             : "") +
                          (client.Identity    is String identity    ? $", identity {identity}"     : "") +
                          (client.Role        is String role        ? $", {role}"                  : "") +
                          (client.Fingerprint is String fingerprint ? $", {fingerprint}"           : ""));

            if (Result.Meter is ModbusQueryMeter meter)
                lines.Add($"  the meter: {meter.Status}" +
                          (meter.CertificateFingerprint is String certificate ? $", certificate {certificate}" : "") +
                          (meter.HostKeyFingerprint     is String hostKey     ? $", host key {hostKey}"        : "") +
                          (meter.TLSVersion             is String tls         ? $", {tls}"                     : "") +
                          (meter.CipherSuite            is String cipher      ? $" {cipher}"                   : ""));

            if (Result.Error is String error)
                lines.Add($"  {error}");

            return [.. lines];

        }

        #endregion

    }

}
