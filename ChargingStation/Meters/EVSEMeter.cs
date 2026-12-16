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

using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation.Meters
{

    /// <summary>
    /// What a command to the session model of a meter came to.
    /// </summary>
    /// <param name="Done">Whether the meter did it.</param>
    /// <param name="Error">Why not.</param>
    /// <param name="Reason">The meter's own code for why not, or 0: 1 a session runs already, 2 none runs, 3 another runs.</param>
    /// <param name="State">The state of the model afterwards: 0 none, 1 running, 2 stopped.</param>
    /// <param name="SessionId">Whose session the model is about afterwards.</param>
    /// <param name="PublicKey">The key the session is signed with, as hex: after a stop, and after a start where the meter signs the reading it began at.</param>
    /// <param name="Document">The OCMF document of the stopped session; after a start, the one of the reading it began at, where the meter signs one.</param>
    public sealed record SessionCommandAnswer(Boolean  Done,
                                              String?  Error,
                                              UInt16   Reason,
                                              UInt16   State,
                                              String?  SessionId,
                                              String?  PublicKey,
                                              String?  Document)
    {

        /// <summary>A session already runs at the meter.</summary>
        public const UInt16 AlreadyRunning = 1;

        /// <summary>No session runs at the meter.</summary>
        public const UInt16 NotRunning     = 2;

        public static SessionCommandAnswer Failed(String  Error,
                                                  UInt16  Reason = 0)

            => new (false, Error, Reason, 0, null, null, null);

    }



    /// <summary>
    /// What the session model of a meter said of the readings at a change of
    /// the tariff, after a command or when asked.
    /// </summary>
    /// <param name="Done">Whether it was done, or read.</param>
    /// <param name="Error">Why not.</param>
    /// <param name="Reason">The meter's own code for why not, or 0: 10 there is no room for another reading.</param>
    /// <param name="Known">Whether the meter takes such readings at all: false for a session model of before them.</param>
    /// <param name="Pending">When the reading commanded for later is due.</param>
    /// <param name="Changes">How many readings at a change of the tariff the session has.</param>
    /// <param name="LastAt">When the last of them was taken.</param>
    /// <param name="Last_kWh">What the meter stood at then.</param>
    public sealed record TariffChangeAnswer(Boolean          Done,
                                            String?          Error,
                                            UInt16           Reason,
                                            Boolean          Known,
                                            DateTimeOffset?  Pending,
                                            UInt16           Changes,
                                            DateTimeOffset?  LastAt,
                                            Decimal?         Last_kWh)
    {

        /// <summary>There is no room for another reading in the session's document.</summary>
        public const UInt16 TooManyReadings = 10;

        public static TariffChangeAnswer Failed(String  Error,
                                                UInt16  Reason = 0)

            => new (false, Error, Reason, true, null, 0, null, null);

        public static TariffChangeAnswer NotKnown(String Error)

            => new (false, Error, 0, false, null, 0, null, null);

    }



    /// <summary>
    /// The energy meter of one EVSE: read as the node reads every meter (see
    /// <see cref="MeterReader"/>), and the charging sessions it signs begun and
    /// ended through its session model.
    /// </summary>
    public sealed class EVSEMeter : MeterReader
    {

        /// <summary>
        /// The EVSE whose meter this is.
        /// </summary>
        public Byte  EVSE  { get; }

        /// <summary>
        /// The meter of one EVSE; read once <see cref="MeterReader.Start"/> is called.
        /// </summary>
        public EVSEMeter(Byte                                                                 EVSE,
                         MeterEndpoint                                                        Endpoint,
                         String                                                               About,
                         Func<ModbusOperation, IdentityChoice>                                IdentityFor,
                         Func<X509Certificate2?, X509Chain?, System.Net.Security.SslPolicyErrors, MeterJudgement> Judge,
                         EventLog                                                             Log,
                         TimeProvider                                                         TimeProvider,
                         TimeSpan?                                                            ReadInterval   = null,
                         TimeSpan?                                                            RetryInterval  = null,
                         IDNSClient?                                                          DNSClient      = null,
                         ExchangeOverConnection?                                              OverConnection = null,
                         TimeSpan?                                                            StaleAfter     = null)

            : base(EVSE.ToString(System.Globalization.CultureInfo.InvariantCulture),
                   Endpoint,
                   About,
                   IdentityFor,
                   Judge,
                   Log,
                   TimeProvider,
                   ReadInterval,
                   RetryInterval,
                   DNSClient,
                   OverConnection,
                   StaleAfter)

        {
            this.EVSE = EVSE;
        }


        #region Command(Command, Parameters, CancellationToken)

        /// <summary>
        /// Give the session model of the meter a command - its parameters first,
        /// then the command, over one connection shown the identity this
        /// station writes with - and read what the model says afterwards: its
        /// state, whose session it is, and, once a session was stopped, the key
        /// and the document.
        /// </summary>
        /// <remarks>
        /// One connection for all of it, because the meter keeps what a
        /// connection wrote for that connection's next command and nobody
        /// else's. A connection of its own besides, for the same reason as
        /// <see cref="Ask"/>: the reading loop's shows the identity that reads.
        /// </remarks>
        /// <param name="Command">What to do: <see cref="MeterSessionModel.Start"/> or <see cref="MeterSessionModel.Stop"/>.</param>
        /// <param name="Parameters">The points to write first, each with its length and its text.</param>
        /// <param name="CancellationToken">To give up.</param>
        public Task<SessionCommandAnswer> Command(UInt16                                                        Command,
                                                  IEnumerable<(UInt16 Point, UInt16 Length, String? Text)>      Parameters,
                                                  CancellationToken                                             CancellationToken)

            => OverTheSessionModel(
                   ModbusOperation.Write,
                   "beginning or ending a signed session is a write",
                   async (connection, read, at, model, identity) => {

                       var refused = await Write(connection, identity, at, Parameters.Select(parameter => (parameter.Point, MeterSessionModel.Encode(parameter.Text, parameter.Length))), Command, CancellationToken);

                       if (refused is not null)
                           return SessionCommandAnswer.Failed(
                                      refused.Value.Why ?? $"The meter at {Endpoint} refused '{identity.Role}' to {(Command == MeterSessionModel.Start ? "begin" : "end")} the session.",
                                      refused.Value.Reason
                                  );

                       var status = await read((UInt16) (at + MeterSessionModel.State), 1);
                       var whose  = MeterSessionModel.Decode(await read((UInt16) (at + MeterSessionModel.CurrentSessionId), MeterSessionModel.SessionIdLength));

                       String? publicKey = null;
                       String? document  = null;

                       // Once stopped, the session's document; once begun, the
                       // document of the reading it began at, signed on its
                       // own - none at a meter of before those.
                       if (status[0] == MeterSessionModel.StateStopped ||
                           (Command == MeterSessionModel.Start && status[0] == MeterSessionModel.StateRunning))
                       {
                           publicKey = await TextBehindItsLength(read, (UInt16) (at + MeterSessionModel.PublicKeyLength), (UInt16) (at + MeterSessionModel.PublicKey));
                           document  = await TextBehindItsLength(read, (UInt16) (at + MeterSessionModel.DocumentLength),  (UInt16) (at + MeterSessionModel.Document));
                       }

                       log.Notice($"{About}: the meter at {Endpoint} was told to {(Command == MeterSessionModel.Start ? "begin" : "end")} the session '{whose}' " +
                                  $"as '{identity.Label}' ({identity.Role}).",
                                  "meter", "sessions");

                       return new SessionCommandAnswer(true, null, 0, status[0], whose, publicKey, document);

                   },
                   why => SessionCommandAnswer.Failed(why),
                   CancellationToken
               );

        #endregion

        #region TariffChange(SessionId, TariffText, At, CancellationToken)

        /// <summary>
        /// Have the meter take a reading at a change of the tariff, OCMF "T",
        /// into the session it measures: at the given moment by its own clock,
        /// or at once where none is given or it has passed. Answers what the
        /// model says afterwards: the reading waiting, and the last one taken.
        /// </summary>
        /// <param name="SessionId">The session meant: refused where another runs.</param>
        /// <param name="TariffText">The tariff from that reading on, where it changes; null for a cut alone.</param>
        /// <param name="At">When; null for at once.</param>
        /// <param name="CancellationToken">To give up.</param>
        public Task<TariffChangeAnswer> TariffChange(String           SessionId,
                                                     String?          TariffText,
                                                     DateTimeOffset?  At,
                                                     CancellationToken CancellationToken)

            => OverTheSessionModel(
                   ModbusOperation.Write,
                   "a reading at a change of the tariff is a write",
                   async (connection, read, at, model, identity) => {

                       if (model.Length < MeterSessionModel.LengthWithTariffChanges)
                           return TariffChangeAnswer.NotKnown($"The meter at {Endpoint} takes no reading at a change of the tariff: its session model is of before them.");

                       var seconds    = At is DateTimeOffset moment ? (UInt32) Math.Max(0, moment.ToUnixTimeSeconds()) : 0u;

                       IEnumerable<(UInt16, UInt16[])> parameters = [
                           (MeterSessionModel.SessionId,  MeterSessionModel.Encode(SessionId, MeterSessionModel.SessionIdLength)),
                           (MeterSessionModel.At,         [ (UInt16) (seconds >> 16), (UInt16) (seconds & 0xFFFF) ])
                       ];

                       if (TariffText is not null)
                           parameters = parameters.Append((MeterSessionModel.TariffText, MeterSessionModel.Encode(TariffText, MeterSessionModel.TariffTextLength)));

                       var refused = await Write(connection, identity, at, parameters, MeterSessionModel.TariffChange, CancellationToken);

                       if (refused is not null)
                           return TariffChangeAnswer.Failed(
                                      refused.Value.Why ?? $"The meter at {Endpoint} refused '{identity.Role}' a reading at a change of the tariff.",
                                      refused.Value.Reason
                                  );

                       var answer = await TariffChangesOf(read, at);

                       log.Notice($"{About}: the meter at {Endpoint} was told to take a reading at a change of the tariff into the session '{SessionId}' " +
                                  (At is DateTimeOffset when && seconds > 0 ? $"at {when.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z " : "at once ") +
                                  $"as '{identity.Label}' ({identity.Role}).",
                                  "meter", "sessions");

                       return answer;

                   },
                   why => TariffChangeAnswer.Failed(why),
                   CancellationToken
               );

        #endregion

        #region TariffChanges(CancellationToken)

        /// <summary>
        /// What the session model says of the readings at a change of the
        /// tariff: the one waiting, how many there are, and the last one taken.
        /// A read, over a connection shown the identity this station reads with.
        /// </summary>
        public Task<TariffChangeAnswer> TariffChanges(CancellationToken CancellationToken)

            => OverTheSessionModel(
                   ModbusOperation.Read,
                   "reading the session model is a read",
                   (connection, read, at, model, identity) =>
                       model.Length < MeterSessionModel.LengthWithTariffChanges
                           ? Task.FromResult(TariffChangeAnswer.NotKnown($"The meter at {Endpoint} takes no reading at a change of the tariff: its session model is of before them."))
                           : TariffChangesOf(read, at),
                   why => TariffChangeAnswer.Failed(why),
                   CancellationToken
               );

        private static async Task<TariffChangeAnswer> TariffChangesOf(ReadRegisters  Read,
                                                                      UInt16         At)
        {

            var registers  = await Read((UInt16) (At + MeterSessionModel.Pending), (UInt16) (MeterSessionModel.LengthWithTariffChanges - MeterSessionModel.Pending));

            UInt32 Seconds(Int32 Point)
                => ((UInt32) registers[Point - MeterSessionModel.Pending] << 16) | registers[Point - MeterSessionModel.Pending + 1];

            var pending    = Seconds(MeterSessionModel.Pending);
            var lastTime   = Seconds(MeterSessionModel.LastChangeTime);
            var value      = registers[(MeterSessionModel.LastChangeValue - MeterSessionModel.Pending)..(MeterSessionModel.LengthWithTariffChanges - MeterSessionModel.Pending)].
                                 Aggregate(0UL, (sum, register) => (sum << 16) | register);

            return new TariffChangeAnswer(
                       Done:      true,
                       Error:     null,
                       Reason:    0,
                       Known:     true,
                       Pending:   pending  == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(pending),
                       Changes:   registers[MeterSessionModel.TariffChanges - MeterSessionModel.Pending],
                       LastAt:    lastTime == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(lastTime),
                       Last_kWh:  lastTime == 0 ? null : value / 1_000_000m
                   );

        }

        #endregion


        #region (private) OverTheSessionModel(Operation, WhatItIs, Work, Failed, CancellationToken)

        /// <summary>
        /// Do something with the session model of the meter, over a connection
        /// of its own shown the identity this station uses for the operation;
        /// what goes wrong on the way is said in a sentence.
        /// </summary>
        private async Task<T> OverTheSessionModel<T>(ModbusOperation                                                                             Operation,
                                                     String                                                                                      WhatItIs,
                                                     Func<ModbusTLSConnection, ReadRegisters, UInt16, SunSpecModel, MeterIdentity, Task<T>>      Work,
                                                     Func<String, T>                                                                             Failed,
                                                     CancellationToken                                                                           CancellationToken)
        {

            if (Endpoint.IsOverAConnection)
                return Failed($"The meter at {Endpoint} is read over a connection of this station, and signed sessions are begun and ended over Modbus/TLS only so far.");

            var choice = identityFor(Operation);

            using var identity = choice.Identity;

            if (identity is null)
                return Failed($"There is no TLS identity to {(Operation == ModbusOperation.Write ? "write to" : "read")} the meter at {Endpoint} with, and {WhatItIs}. " +
                              (choice.Why ?? "Choose the identity it is written with on the Meters page."));

            MeterJudgement? judgement = null;

            try
            {

                await using var connection = await ModbusTLSConnection.Open(
                                                       Endpoint.Host,
                                                       Endpoint.Port,
                                                       dnsClient,
                                                       identity.Certificate,
                                                       identity.Intermediates,
                                                       (sender, certificate, chain, errors) => {
                                                           judgement = judge(certificate as X509Certificate2, chain, errors);
                                                           return judgement.Accepted;
                                                       },
                                                       DefaultTimeout,
                                                       CancellationToken
                                                   );

                ReadRegisters read = (first, count) => connection.ReadHoldingRegisters(Endpoint.Unit, first, count, DefaultTimeout, CancellationToken);

                var device = await SunSpecDevice.Discover(read);

                if (device.Sessions is not SunSpecModel model)
                    return Failed($"The meter at {Endpoint} has no session model ({MeterSessionModel.Id}) among its models " +
                                  $"({String.Join(", ", device.Models.Select(m => m.Id))}), so it signs no charging session.");

                return await Work(connection, read, (UInt16) (model.Address + 2), model, identity);

            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (judgement is { Accepted: false })
            {
                return Failed($"The meter at {Endpoint} is not believed: {judgement.Why ?? judgement.Outcome}");
            }
            catch (AuthenticationException e)
            {
                return Failed($"The TLS handshake with the meter at {Endpoint} failed: {e.GetBaseException().Message}");
            }
            catch (ModbusException e)
            {
                return Failed($"The meter at {Endpoint} refused '{identity.Role}': {e.Code}.");
            }
            catch (NotASunSpecMeter e)
            {
                return Failed($"The meter at {Endpoint} answered, but not as a SunSpec meter this station can read: {e.Message}");
            }
            catch (Exception e)
            {
                return Failed($"The meter at {Endpoint} could not be told: {e.GetBaseException().Message}");
            }

        }

        #endregion

        #region (private) Write(Connection, Identity, At, Parameters, Command, CancellationToken)

        /// <summary>
        /// Write the parameters of a command, then the command; null where the
        /// meter took it, else why not - in its words, where it says them.
        /// </summary>
        private async Task<(String? Why, UInt16 Reason)?> Write(ModbusTLSConnection                       Connection,
                                                                MeterIdentity                             Identity,
                                                                UInt16                                    At,
                                                                IEnumerable<(UInt16 Point, UInt16[] Registers)>  Parameters,
                                                                UInt16                                    Command,
                                                                CancellationToken                         CancellationToken)
        {

            foreach (var (point, registers) in Parameters)
            {

                for (var done = 0; done < registers.Length; done += MeterSessionModel.MaxWrite)
                {

                    var answer = await Connection.Exchange(
                                           Endpoint.Unit,
                                           ModbusPDU.BuildWriteMultipleRegisters(
                                               (UInt16) (At + point + done),
                                               registers[done..Math.Min(registers.Length, done + MeterSessionModel.MaxWrite)]
                                           ),
                                           DefaultTimeout,
                                           CancellationToken
                                       );

                    if (ModbusPDU.TryGetException(answer) is ModbusExceptionCode refused)
                        return ($"The meter at {Endpoint} refused '{Identity.Role}' writing the session's parameters: {refused}.", 0);

                }

            }

            var commanded = await Connection.Exchange(
                                      Endpoint.Unit,
                                      ModbusPDU.BuildWriteSingleRegister((UInt16) (At + MeterSessionModel.Command), Command),
                                      DefaultTimeout,
                                      CancellationToken
                                  );

            if (ModbusPDU.TryGetException(commanded) is not ModbusExceptionCode code)
                return null;

            // Why, where the meter says: its error registers are this
            // connection's.
            String? why    = null;
            UInt16  reason = 0;

            if (code != ModbusExceptionCode.IllegalFunction)
            {
                var error = await Connection.ReadHoldingRegisters(Endpoint.Unit, (UInt16) (At + MeterSessionModel.Error), (UInt16) (MeterSessionModel.ErrorText + MeterSessionModel.ErrorTextLength - MeterSessionModel.Error), DefaultTimeout, CancellationToken);
                reason    = error[0];
                why       = MeterSessionModel.Decode(error[(MeterSessionModel.ErrorText - MeterSessionModel.Error)..]);
            }

            return (String.IsNullOrWhiteSpace(why)
                        ? $"The meter at {Endpoint} refused '{Identity.Role}' command {Command}: {code}."
                        : why,
                    reason);

        }

        #endregion

        #region (private static) TextBehindItsLength(Read, LengthAt, TextAt)

        /// <summary>
        /// A text whose length in bytes is in the register before it, in as many
        /// reads as it takes.
        /// </summary>
        private static async Task<String?> TextBehindItsLength(ReadRegisters  Read,
                                                               UInt16         LengthAt,
                                                               UInt16         TextAt)
        {

            var bytes = (await Read(LengthAt, 1))[0];

            if (bytes == 0)
                return null;

            var registers = await SunSpecDevice.ReadBlock(Read, TextAt, (bytes + 1) / 2);

            return MeterSessionModel.Decode(registers);

        }

        #endregion


    }

}
