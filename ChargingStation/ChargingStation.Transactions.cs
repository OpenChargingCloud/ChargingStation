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
using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Transactions;

using OCPPv1_6   = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1   = cloud.charging.open.protocols.OCPPv2_1;
using ResultCode = cloud.charging.open.protocols.OCPP.ResultCode;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// Why a transaction ended, as this station knows it.
    /// </summary>
    public enum TransactionStop
    {

        /// <summary>
        /// Stopped here: by the card that started it, a local app, the web
        /// interface.
        /// </summary>
        Local,

        /// <summary>
        /// Its EVSE was changed or is no longer there.
        /// </summary>
        Removed,

        /// <summary>
        /// The station restarted at once.
        /// </summary>
        ImmediateReset,

        /// <summary>
        /// The station stopped while it was running, and found it so when it
        /// started again.
        /// </summary>
        PowerLoss,

        /// <summary>
        /// Stopped by the back end: a RequestStopTransaction - somebody who
        /// paid on the CSMS's page and stopped there, an app, the hotline.
        /// </summary>
        Remote,

        /// <summary>
        /// It took the most energy it was held to: the kWh of the charging
        /// ticket it was started on.
        /// </summary>
        EnergyLimitReached,

        /// <summary>
        /// It ran the longest time it was held to: the minutes of the charging
        /// ticket it was started on.
        /// </summary>
        TimeLimitReached

    }


    /// <summary>
    /// The charging sessions of this station, told to its back end as
    /// transactions over OCPP: a TransactionEvent Started and Ended in OCPP
    /// 2.1, a StartTransaction and a StopTransaction in OCPP 1.6
    /// (Node-Connections-Concept.md 3.6.10, round T1).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A transaction is owned by the peer that was the primary when it began
    /// (EVQITransport 11.4.2), and that peer is told of it to its end, in the
    /// version that peer speaks. A station without a back end has no owner to
    /// tell: its sessions are kept as transactions all the same, and told to
    /// nobody.
    /// </para>
    /// <para>
    /// What is told waits in the queue of the OCPP node, kept on disk and of
    /// the class "transaction", which goes last where a queue is full: until
    /// the back end accepted this station, while its line is down, and when it
    /// did not take a message, which is tried again. A queue sends in order,
    /// so the end of a transaction never overtakes its start - and an OCPP 1.6
    /// back end has answered the start with its transactionId by the time the
    /// end is sent.
    /// </para>
    /// <para>
    /// What is counted for each back end is kept with the transaction, on
    /// disk: the seqNo of OCPP 2.1, counted when a message is queued for it,
    /// and the transactionId an OCPP 1.6 back end gave it. A restart in the
    /// middle of a transaction keeps both, and the owner.
    /// </para>
    /// <para>
    /// The end waits for the meter: where it signs the session, its OCMF
    /// document goes with the end - as the signedMeterValue of the reading in
    /// OCPP 2.1, as a sampled value of the format SignedData in the
    /// transactionData of OCPP 1.6 -, and the reading it signed is the one
    /// told.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// What a TransactionEvent of OCPP 2.1 waits in the queue as.
        /// </summary>
        public const String TransactionEventKind  = "TransactionEvent";

        /// <summary>
        /// What a StartTransaction of OCPP 1.6 waits in the queue as.
        /// </summary>
        public const String StartTransactionKind  = "StartTransaction";

        /// <summary>
        /// What a StopTransaction of OCPP 1.6 waits in the queue as.
        /// </summary>
        public const String StopTransactionKind   = "StopTransaction";

        /// <summary>
        /// The security event a back end is told when it became the owner of a
        /// transaction whose owner is no longer a peer of this station.
        /// </summary>
        public const String TransactionOwnerRemoved = "TransactionOwnerRemoved";

        private readonly Lock transactionsLock = new();

        #endregion

        #region Properties

        /// <summary>
        /// The transactions of this station: the running ones, and the ended
        /// ones as long as a queue may hold a message of them.
        /// </summary>
        public TransactionStore  Transactions  { get; }

        #endregion


        #region (private) TransactionBegan(EVSEId, Session, SignedSession, RemoteStartId, Ticket, Offline)

        /// <summary>
        /// A session began: it is a transaction, owned by the primary back end
        /// of OCPP, and that one is told.
        /// </summary>
        /// <param name="RemoteStartId">The id the CSMS gave the start, where it started it.</param>
        /// <param name="Ticket">The charging ticket it was started on, and the evidence of it, where it was.</param>
        /// <param name="Offline">Whether this station reached no back end when it began, where that is told.</param>
        private void TransactionBegan(Byte                EVSEId,
                                      ChargingSession     Session,
                                      String?             SignedSession,
                                      UInt64?             RemoteStartId   = null,
                                      TransactionTicket?  Ticket          = null,
                                      Boolean?            Offline         = null)
        {

            try
            {

                var (tokenType, token) = TokenOf(Session);
                var owner              = PrimaryNow();

                var transaction = new StationTransaction(
                                      Id:             Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                                      EVSE:           EVSEId,
                                      Connector:      1,
                                      Method:         Session.Method.ToString(),
                                      TokenType:      tokenType,
                                      Token:          token,
                                      StartedAt:      Session.StartedAt,
                                      MeterStart_Wh:  MeterOf(EVSEId)?.Reading?.Imported_Wh,
                                      Owner:          owner?.Peer,
                                      Peers:          new Dictionary<String, TransactionPeer>(),
                                      SignedSession:  SignedSession,
                                      RemoteStartId:  RemoteStartId,
                                      Ticket:         Ticket,
                                      Offline:        Offline
                                  );

                lock (transactionsLock)
                {

                    Transactions.Keep(transaction, TimeProvider.GetUtcNow());

                    if (owner is not null)
                        QueueStart(transaction.Id, owner.Value.Peer, owner.Value.Connection);

                    // Its meter values while it runs, where the station is set
                    // to tell them - see ChargingStation.MeterValues.cs.
                    StartSampling(transaction);

                }

                Log.Info(
                    owner is null
                        ? $"EVSE {EVSEId}: transaction {transaction.Id} began; this station has no back end to tell."
                        : $"EVSE {EVSEId}: transaction {transaction.Id} began, owned by {owner.Value.Peer}.",
                    "ocpp", "transactions"
                );

            }
            catch (Exception e)
            {
                Log.Warning($"EVSE {EVSEId}: the transaction of the session that began could not be kept: {e.Message}", "ocpp", "transactions");
            }

        }

        #endregion

        #region (private) TransactionEnded(EVSEId, Why, StoppedAt, Signing)

        /// <summary>
        /// The session at an EVSE ended: so did its transaction, and its owner
        /// is told - once the meter, where it signs the session, is done with
        /// it.
        /// </summary>
        /// <param name="EVSEId">The EVSE.</param>
        /// <param name="Why">Why it ended.</param>
        /// <param name="StoppedAt">When.</param>
        /// <param name="WaitsForTheMeter">Whether the meter is ending its session: the end is told after.</param>
        private void TransactionEnded(Byte             EVSEId,
                                      TransactionStop  Why,
                                      DateTimeOffset   StoppedAt,
                                      Boolean          WaitsForTheMeter)
        {

            StationTransaction? ended;

            try
            {

                lock (transactionsLock)
                {

                    if (Transactions.RunningAt(EVSEId) is not StationTransaction running)
                        return;

                    ended = Transactions.Change(
                                running.Id,
                                transaction => transaction with {
                                                   StoppedAt     = StoppedAt,
                                                   StopReason    = Why.ToString(),
                                                   MeterStop_Wh  = MeterOf(EVSEId)?.Reading?.Imported_Wh
                                               },
                                TimeProvider.GetUtcNow()
                            );

                }

            }
            catch (Exception e)
            {
                Log.Warning($"EVSE {EVSEId}: the end of its transaction could not be kept: {e.Message}", "ocpp", "transactions");
                return;
            }

            if (ended is null)
                return;

            StopSampling(ended.Id);

            // After what the meter is told of the session at this EVSE: the
            // same EVSE's work is done one thing after the other.
            if (WaitsForTheMeter && !signingStops.IsCancellationRequested)
                Signing(EVSEId, () => { TellTheEnd(ended.Id); return Task.CompletedTask; });

            else
                TellTheEnd(ended.Id);

        }

        #endregion

        #region (private) TellTheEnd(TransactionId)

        /// <summary>
        /// Queue the end of a transaction for its owner, with what the meter
        /// signed where it signed the session.
        /// </summary>
        private void TellTheEnd(String TransactionId)
        {

            try
            {

                lock (transactionsLock)
                {

                    if (Transactions.Of(TransactionId) is not StationTransaction transaction || transaction.EndQueued)
                        return;

                    // The reading the meter signed is the one told.
                    if (transaction.SignedSession is String signedId &&
                        SignedSessions.Of(signedId) is SignedSession { StopValue: Decimal stop_kWh })
                        transaction = Transactions.Change(transaction.Id, current => current with { MeterStop_Wh = stop_kWh * 1000m }, TimeProvider.GetUtcNow())
                                          ?? transaction;

                    if (OwnerOf(transaction) is (String peer, ConnectionEntry connection))
                        QueueEnd(transaction.Id, peer, connection);

                    var ended = Transactions.Change(transaction.Id, current => current with { EndQueued = true }, TimeProvider.GetUtcNow());

                    Log.Info($"EVSE {transaction.EVSE}: transaction {transaction.Id} ended ({transaction.StopReason}).", "ocpp", "transactions");

                    // Told to nobody, and no message of it in any queue: there
                    // is nothing it is kept for.
                    if (ended is not null && !ended.Peers.Values.Any(counted => counted.StartQueued))
                        Transactions.Forget(ended.Id, TimeProvider.GetUtcNow());

                }

            }
            catch (Exception e)
            {
                Log.Warning($"The end of transaction {TransactionId} could not be told: {e.Message}", "ocpp", "transactions");
            }

        }

        #endregion

        #region (private) EndTransactionsOfBefore()

        /// <summary>
        /// What was running when this station last stopped is not running now:
        /// ended, as a power loss, and told - and an end that was not told
        /// then is told now.
        /// </summary>
        private void EndTransactionsOfBefore()
        {

            var now = TimeProvider.GetUtcNow();

            foreach (var transaction in Transactions.All.Where(transaction => !transaction.EndQueued))
            {

                try
                {

                    if (transaction.IsRunning)
                    {
                        Transactions.Change(transaction.Id, current => current with { StoppedAt = now, StopReason = TransactionStop.PowerLoss.ToString() }, now);
                        Log.Notice($"EVSE {transaction.EVSE}: transaction {transaction.Id} was running when this station stopped; it is ended as a power loss.", "ocpp", "transactions");
                    }

                    TellTheEnd(transaction.Id);

                }
                catch (Exception e)
                {
                    Log.Warning($"Transaction {transaction.Id} of before could not be ended: {e.Message}", "ocpp", "transactions");
                }

            }

        }

        #endregion


        #region (private) PrimaryNow() / OwnerOf(Transaction) / ConnectionsOf(Peer)

        /// <summary>
        /// The primary back end of OCPP now, as its peer and the connection that
        /// is the primary; null where there is none.
        /// </summary>
        private (String Peer, ConnectionEntry Connection)? PrimaryNow()
        {

            foreach (var connection in Connections.Connections)
                if (connection.Use == ConnectionUse.OCPP && IsPrimary(connection))
                    return (Connections.PeerOf(connection.Id)?.Id ?? connection.Id, connection);

            return null;

        }

        /// <summary>
        /// The connections of the given peer over OCPP.
        /// </summary>
        private IReadOnlyList<ConnectionEntry> ConnectionsOf(String Peer)

            => [.. Connections.Connections.Where(connection => connection.Use == ConnectionUse.OCPP &&
                                                               (Connections.PeerOf(connection.Id)?.Id ?? connection.Id) == Peer)];

        /// <summary>
        /// Who is told of a transaction, and over which of its connections: its
        /// owner. An owner that is no longer a peer of this station hands it to
        /// the primary of now, which is told so with a security event
        /// (Node-Connections-Concept.md 3.6.10, point 4). Null where nobody is
        /// to be told. Called with the transactions locked.
        /// </summary>
        private (String Peer, ConnectionEntry Connection)? OwnerOf(StationTransaction Transaction)
        {

            if (Transaction.Owner is not String owner)
                return null;

            var connections = ConnectionsOf(owner);

            if (connections.Count > 0)
                return (owner, connections.FirstOrDefault(IsPrimary) ?? connections[0]);

            if (PrimaryNow() is not (String peer, ConnectionEntry connection))
            {
                Log.Warning($"Transaction {Transaction.Id}: its owner {owner} is no longer a peer of this station, and there is no primary to hand it to.", "ocpp", "transactions");
                return null;
            }

            Transactions.Change(Transaction.Id, current => current with { Owner = peer }, TimeProvider.GetUtcNow());

            var why = $"Transaction {Transaction.Id} of EVSE {Transaction.EVSE} was owned by {owner}, which is no longer a peer of this station: it is {peer}'s now.";

            Log.Warning(why, "ocpp", "transactions");

            var destination = IsPrimary(connection) ? (NetworkingNode_Id?) null : NextHopOf(connection);

            _ = connection.OCPPVersion == OCPPVersion.OCPP1_6
                    ? cs01.QueueSecurityEventAsync(OCPPv1_6.SecurityEvent.    Parse(TransactionOwnerRemoved), why, Destination: destination)
                    : cs02.QueueSecurityEventAsync(OCPPv2_1.SecurityEventType.Parse(TransactionOwnerRemoved), why, Destination: destination);

            return (peer, connection);

        }

        #endregion

        #region (private) QueueStart(TransactionId, Peer, Connection) / QueueEnd(TransactionId, Peer, Connection)

        /// <summary>
        /// Queue the start of a transaction for the given peer, over the node of
        /// the version its connection speaks. Called with the transactions locked.
        /// </summary>
        private void QueueStart(String           TransactionId,
                                String           Peer,
                                ConnectionEntry  Connection)
        {

            if (Transactions.Of(TransactionId) is not StationTransaction transaction)
                return;

            var counted = transaction.PeerOf(Peer);

            if (counted.StartQueued)
                return;

            var payload = PayloadOf(transaction, Peer, Started: true);

            if (Connection.OCPPVersion == OCPPVersion.OCPP1_6)
            {
                Transactions.Change(TransactionId, current => current.WithPeer(Peer, counted with { StartQueued = true }), TimeProvider.GetUtcNow());
                _ = cs01.QueueAsync(StartTransactionKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));
            }

            else
            {
                payload["seqNo"] = counted.NextSeqNo;
                Transactions.Change(TransactionId, current => current.WithPeer(Peer, counted with { StartQueued = true, NextSeqNo = counted.NextSeqNo + 1 }), TimeProvider.GetUtcNow());
                _ = cs02.QueueAsync(TransactionEventKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));
            }

        }

        /// <summary>
        /// Queue the end of a transaction for the given peer - after its start,
        /// where that peer was never told of it. Called with the transactions
        /// locked.
        /// </summary>
        private void QueueEnd(String           TransactionId,
                              String           Peer,
                              ConnectionEntry  Connection)
        {

            QueueStart(TransactionId, Peer, Connection);

            if (Transactions.Of(TransactionId) is not StationTransaction transaction)
                return;

            var counted = transaction.PeerOf(Peer);
            var payload = PayloadOf(transaction, Peer, Started: false);

            if (Connection.OCPPVersion == OCPPVersion.OCPP1_6)
                _ = cs01.QueueAsync(StopTransactionKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));

            else
            {
                payload["seqNo"] = counted.NextSeqNo;
                Transactions.Change(TransactionId, current => current.WithPeer(Peer, counted with { NextSeqNo = counted.NextSeqNo + 1 }), TimeProvider.GetUtcNow());
                _ = cs02.QueueAsync(TransactionEventKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));
            }

        }

        /// <summary>
        /// The queue a message for the back end of the given connection goes
        /// into: the node's own, kept on disk, where it is the primary; one of
        /// its own otherwise.
        /// </summary>
        private NetworkingNode_Id? DestinationOf(ConnectionEntry Connection)
            => IsPrimary(Connection) ? null : NextHopOf(Connection);

        #endregion

        #region (private) PayloadOf(Transaction, Peer, Started)

        /// <summary>
        /// What waits in the queue for one start or end: what either version
        /// builds its request from when it is sent.
        /// </summary>
        private JObject PayloadOf(StationTransaction  Transaction,
                                  String              Peer,
                                  Boolean             Started)
        {

            var payload = new JObject(
                              new JProperty("transaction",  Transaction.Id),
                              new JProperty("peer",         Peer),
                              new JProperty("eventType",    Started ? "Started" : "Ended"),
                              new JProperty("timestamp",    StationTransaction.Moment(Started ? Transaction.StartedAt : Transaction.StoppedAt ?? TimeProvider.GetUtcNow())),
                              new JProperty("evse",         Transaction.EVSE),
                              new JProperty("connector",    Transaction.Connector),
                              new JProperty("method",       Transaction.Method)
                          );

            if (Transaction.TokenType is String tokenType && Transaction.Token is String token)
            {
                payload["tokenType"] = tokenType;
                payload["token"]     = token;
            }

            if ((Started ? Transaction.MeterStart_Wh : Transaction.MeterStop_Wh) is Decimal meter_Wh)
                payload["meter_Wh"] = meter_Wh;

            if (Transaction.RemoteStartId is UInt64 remoteStartId)
                payload["remoteStartId"] = remoteStartId;

            // A transaction on a charging ticket: under OCPP 1.6 named by its
            // EMSP and the whole of the ticket's id, "DE*GDF*3f2a...a55" - 39
            // characters, longer than the CiString20 of 1.6 on purpose, as
            // Achim decided on 2026-12-07: by the 20 characters of section
            // 10.8 alone a CSMS cannot tell a ticket from a card, nor learn
            // whose it is. Its start carries the ticket and the start request
            // - in this event alone, not in every one (10.11): the
            // TransactionEvent Started of OCPP 2.1, and the StartTransaction
            // of OCPP 1.6 in its customData as well (Achim, 2026-12-11).
            if (Transaction.Ticket is TransactionTicket ticket)
            {

                if (Transaction.Token is String ticketId)
                    payload["idTag"] = TicketIdTag16(ticket.EMSP, ticketId);

                if (Started)
                    payload["ticket"] = ticket.ToJSON();

            }

            if (Started && Transaction.Offline is Boolean offline)
                payload["offline"] = offline;

            if (!Started)
            {

                payload["stopReason"] = Transaction.StopReason ?? TransactionStop.Local.ToString();

                if (Transaction.SignedSession is String signedId &&
                    SignedSessions.Of(signedId) is SignedSession { Document: String document } signed)
                {
                    payload["ocmf"] = document;
                    if (signed.PublicKey is String publicKey)
                        payload["publicKey"] = publicKey;
                }

            }

            return payload;

        }

        #endregion

        #region (private static) TokenOf(Session)

        /// <summary>
        /// The token a session was started with, as OCPP 2.1 types it: a card's
        /// UID, at the reader or held up by an app; a contract for Plug and
        /// Charge; what the back end started it with; the ticket's id for a
        /// charging ticket. A payment at the screen has none: it identifies a
        /// payment, not a person.
        /// </summary>
        private static (String? Type, String? Token) TokenOf(ChargingSession Session)

            => Session.TokenUID is not String uid
                   ? (null, null)
                   : Session.Method switch {
                         AuthorizationMethod.PnC             => (OCPPv2_1.IdTokenType.eMAID.         ToString(), uid),
                         AuthorizationMethod.Remote          => (OCPPv2_1.IdTokenType.Central.       ToString(), uid),
                         // Paid on the CSMS's page: the token the CSMS started it with.
                         AuthorizationMethod.AdHoc           => (OCPPv2_1.IdTokenType.Central.       ToString(), uid),
                         AuthorizationMethod.ChargingTicket  => (OCPPv2_1.IdTokenType.ChargingTicket.ToString(), uid),
                         _                                   => (OCPPv2_1.IdTokenType.ISO14443.      ToString(), uid)
                     };

        #endregion


        #region (private) AttachTransactions(ChargePoint, ChargingStation)

        /// <summary>
        /// The nodes send what this station queued of its transactions.
        /// </summary>
        private void AttachTransactions(OCPPv1_6.TestChargePointNode         ChargePoint,
                                        OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {
            ChargePoint.    SendQueued = (message, destination) => SendQueued16(ChargePoint,     message, destination);
            ChargingStation.SendQueued = (message, destination) => SendQueued21(ChargingStation, message, destination);
        }

        #endregion

        #region (private) SendQueued21(Node, Message, Destination)

        /// <summary>
        /// Send a TransactionEvent of the queue of OCPP 2.1, answering whether
        /// its back end took it. One that cannot be read is let go, and said: it
        /// would hold up everything behind it.
        /// </summary>
        private async Task<Boolean> SendQueued21(OCPPv2_1.CS.TestChargingStationNode  Node,
                                                 QueuedMessage                        Message,
                                                 NetworkingNode_Id                    Destination)
        {

            if (Message.Kind != TransactionEventKind)
            {
                Log.Warning($"A queued '{Message.Kind}' of OCPP 2.1 is nothing this station sends: let go.", "ocpp", "transactions");
                return true;
            }

            var payload = Message.Payload;

            if (payload["transaction"]?.Value<String>() is not String id                                                ||
                payload["peer"]?.       Value<String>() is not String peer                                              ||
                !Enum.TryParse<OCPPv2_1.TransactionEvents>(payload["eventType"]?.Value<String>(), out var eventType)  ||
                !StationTransaction.TryMoment(payload["timestamp"], out var timestamp)                                   ||
                payload["seqNo"]?.Type != JTokenType.Integer                                                              ||
                payload["evse"]?. Type != JTokenType.Integer)
            {
                Log.Warning($"A queued TransactionEvent could not be read, and is let go: {payload.ToString(Newtonsoft.Json.Formatting.None)}", "ocpp", "transactions");
                return true;
            }

            var started   = eventType == OCPPv2_1.TransactionEvents.Started;
            var updated   = eventType == OCPPv2_1.TransactionEvents.Updated;
            var evse      = payload["evse"]!.Value<Byte>();
            var connector = payload["connector"]?.Type == JTokenType.Integer ? payload["connector"]!.Value<Byte>() : (Byte) 1;
            var stop      = Enum.TryParse<TransactionStop>(payload["stopReason"]?.Value<String>(), out var why) ? why : TransactionStop.Local;

            // The CSMS's id of the start, where it started it: in every event
            // of the transaction, so that it finds its start in any of them.
            var remoteStartId = payload["remoteStartId"]?.Type == JTokenType.Integer
                                    ? OCPPv2_1.RemoteStart_Id.Parse(payload["remoteStartId"]!.Value<UInt64>())
                                    : (OCPPv2_1.RemoteStart_Id?) null;

            // Where it was started on a charging ticket: in its start, the EMSP
            // as additional info of the token, the limits it is held to, and
            // the ticket, the start request and the challenge as the evidence.
            var ticket    = started ? TransactionTicket.TryParse(payload["ticket"]) : null;

            var idToken   = payload["token"]?.Value<String>() is String token
                                ? new OCPPv2_1.IdToken(token,
                                                       OCPPv2_1.IdTokenType.Parse(payload["tokenType"]?.Value<String>() ?? "ISO14443"),
                                                       ticket is not null
                                                           ? [ new OCPPv2_1.AdditionalInfo(ticket.EMSP, TicketEMSPInfoType) ]
                                                           : null)
                                : new OCPPv2_1.IdToken("",    OCPPv2_1.IdTokenType.NoAuthorization);

            var offline   = started && payload["offline"]?.Type == JTokenType.Boolean
                                ? payload["offline"]!.Value<Boolean>()
                                : (Boolean?) null;

            // The tariff the transaction is charged by from this event on, where
            // the CSMS gave it one or it began with one.
            var tariffId  = payload["tariffId"]?.Value<String>() is String tariff
                                ? OCPPv2_1.Tariff_Id.TryParse(tariff)
                                : null;

            // An event with no reading says none: OCPP knows no meter value
            // without a sampled value.
            var meterValues = updated
                                  ? payload["sampled"] is JArray { Count: > 0 }
                                        ? SampledValues21(payload, timestamp)
                                        : null
                                  : payload["meter_Wh"]?.Type is JTokenType.Float or JTokenType.Integer
                                  ? new[] {
                                        new OCPPv2_1.MeterValue(
                                            timestamp,
                                            [
                                                new OCPPv2_1.SampledValue(
                                                    payload["meter_Wh"]!.AsDecimal(),
                                                    Context:           started ? OCPPv2_1.ReadingContext.TransactionBegin : OCPPv2_1.ReadingContext.TransactionEnd,
                                                    Measurand:         OCPPv2_1.Measurand.Energy_Active_Import_Register,
                                                    SignedMeterValue:  payload["ocmf"]?.Value<String>() is String document
                                                                           ? new OCPPv2_1.SignedMeterValue(document, "OCMF", PublicKey: payload["publicKey"]?.Value<String>())
                                                                           : null,
                                                    UnitOfMeasure:     OCPPv2_1.UnitsOfMeasure.Wh()
                                                )
                                            ]
                                        )
                                    }
                                  : null;

            var response = await OCPPv2_1.CS.IChargingStationNodeExtensions.SendTransactionEvent(
                                     Node,
                                     eventType,
                                     timestamp,
                                     updated
                                         ? OCPPv2_1.TriggerReason.TryParse(payload["trigger"]?.Value<String>() ?? "") ?? OCPPv2_1.TriggerReason.MeterValuePeriodic
                                         : started
                                         ? payload["method"]?.Value<String>() == nameof(AuthorizationMethod.Remote) || remoteStartId is not null
                                               ? OCPPv2_1.TriggerReason.RemoteStart
                                               : OCPPv2_1.TriggerReason.Authorized
                                         : stop switch {
                                               TransactionStop.Local               => OCPPv2_1.TriggerReason.StopAuthorized,
                                               TransactionStop.Remote              => OCPPv2_1.TriggerReason.RemoteStop,
                                               TransactionStop.ImmediateReset      => OCPPv2_1.TriggerReason.ResetCommand,
                                               TransactionStop.EnergyLimitReached  => OCPPv2_1.TriggerReason.EnergyLimitReached,
                                               TransactionStop.TimeLimitReached    => OCPPv2_1.TriggerReason.TimeLimitReached,
                                               _                                   => OCPPv2_1.TriggerReason.AbnormalCondition
                                           },
                                     payload["seqNo"]!.Value<UInt32>(),
                                     new OCPPv2_1.Transaction(
                                         OCPPv2_1.Transaction_Id.Parse(id),
                                         ChargingState:      started || updated ? OCPPv2_1.ChargingStates.Charging : OCPPv2_1.ChargingStates.Idle,
                                         StoppedReason:      started || updated
                                                                 ? null
                                                                 : stop switch {
                                                                       TransactionStop.Local               => OCPPv2_1.StopTransactionReason.Local,
                                                                       TransactionStop.Remote              => OCPPv2_1.StopTransactionReason.Remote,
                                                                       TransactionStop.ImmediateReset      => OCPPv2_1.StopTransactionReason.ImmediateReset,
                                                                       TransactionStop.PowerLoss           => OCPPv2_1.StopTransactionReason.PowerLoss,
                                                                       TransactionStop.EnergyLimitReached  => OCPPv2_1.StopTransactionReason.EnergyLimitReached,
                                                                       TransactionStop.TimeLimitReached    => OCPPv2_1.StopTransactionReason.TimeLimitReached,
                                                                       _                                   => OCPPv2_1.StopTransactionReason.Other
                                                                   },
                                         RemoteStartId:      remoteStartId,
                                         TariffId:           tariffId,
                                         TransactionLimits:  ticket is not null && (ticket.KWh is not null || ticket.Minutes is not null)
                                                                 ? new OCPPv2_1.TransactionLimits(
                                                                       MaxEnergy:  ticket.KWh     is Decimal kWh     ? WattHour.FromKWh(kWh)         : null,
                                                                       MaxTime:    ticket.Minutes is UInt32  minutes ? TimeSpan.FromMinutes(minutes) : null
                                                                   )
                                                                 : null
                                     ),
                                     Offline:      offline,
                                     IdToken:      started ? idToken : null,
                                     EVSE:         new OCPPv2_1.EVSE(OCPPv2_1.EVSE_Id.Parse(evse), OCPPv2_1.Connector_Id.Parse(connector)),
                                     MeterValues:  meterValues,
                                     CustomData:   ticket is not null
                                                       ? new CustomData(Vendor_Id.GraphDefined, TicketEvidenceJSON(ticket))
                                                       : null,
                                     Destination:  SourceRouting.To(Destination)
                                 );

            if (response.Result.ResultCode != ResultCode.OK)
                return false;

            if (started && response.IdTokenInfo is not null)
                Counted(id, peer, counted => counted with { TokenStatus = response.IdTokenInfo.Status.ToString() });

            if (!started && !updated)
                EndTold(id, peer);

            return true;

        }

        #endregion

        #region (private) SendQueued16(Node, Message, Destination)

        /// <summary>
        /// Send a StartTransaction or a StopTransaction of the queue of OCPP 1.6,
        /// answering whether its back end took it: the transactionId it gives
        /// in its answer to the start is kept, and is what the stop names. One
        /// that cannot be read, and a stop whose start was never answered, are
        /// let go, and said: they would hold up everything behind them.
        /// </summary>
        private async Task<Boolean> SendQueued16(OCPPv1_6.TestChargePointNode  Node,
                                                 QueuedMessage                 Message,
                                                 NetworkingNode_Id             Destination)
        {

            if (Message.Kind is not (StartTransactionKind or StopTransactionKind or MeterValuesKind))
            {
                Log.Warning($"A queued '{Message.Kind}' of OCPP 1.6 is nothing this station sends: let go.", "ocpp", "transactions");
                return true;
            }

            var payload = Message.Payload;

            if (payload["transaction"]?.Value<String>() is not String id    ||
                payload["peer"]?.       Value<String>() is not String peer  ||
                !StationTransaction.TryMoment(payload["timestamp"], out var timestamp) ||
                payload["evse"]?.Type != JTokenType.Integer)
            {
                Log.Warning($"A queued {Message.Kind} could not be read, and is let go: {payload.ToString(Newtonsoft.Json.Formatting.None)}", "ocpp", "transactions");
                return true;
            }

            // What the meter said, in whole Wh; a station that reads no meter
            // has nothing else to say for the reading OCPP 1.6 asks for.
            var meter_Wh = payload["meter_Wh"]?.Type is JTokenType.Float or JTokenType.Integer
                               ? Math.Round(payload["meter_Wh"]!.AsDecimal(), MidpointRounding.AwayFromZero)
                               : 0m;

            // An idTag OCPP 1.6 asks for, which a payment at the screen does
            // not have: the way it was started stands in for it. A charging
            // ticket's is told as such: its EMSP and the whole of its id.
            var idTag    = payload["idTag"]?.Value<String>() is String given && OCPPv1_6.IdToken.TryParse(given, out var givenTag)
                               ? givenTag
                               : payload["token"]?.Value<String>() is String token && OCPPv1_6.IdToken.TryParse(token, out var tokenTag)
                               ? tokenTag
                               : OCPPv1_6.IdToken.Parse(payload["method"]?.Value<String>() ?? nameof(AuthorizationMethod.AdHoc));

            if (Message.Kind == StartTransactionKind)
            {

                // Where it was started on a charging ticket, the evidence goes
                // where OCPP 2.1 has it: in the customData of its start.
                var ticket  = TransactionTicket.TryParse(payload["ticket"]);

                var started = await OCPPv1_6.CP.IChargePointNodeExtensions.SendStartTransactionNotification(
                                        Node,
                                        OCPPv1_6.Connector_Id.Parse(payload["evse"]!.Value<Byte>()),
                                        idTag,
                                        timestamp,
                                        WattHour.FromWh(meter_Wh),
                                        CustomData:   ticket is not null
                                                          ? new CustomData(Vendor_Id.GraphDefined, TicketEvidenceJSON(ticket))
                                                          : null,
                                        Destination:  SourceRouting.To(Destination)
                                    );

                if (started.Result.ResultCode != ResultCode.OK)
                    return false;

                Counted(id, peer, counted => counted with {
                                                 TransactionId16  = started.TransactionId.Value,
                                                 TokenStatus      = started.IdTagInfo.Status.ToString()
                                             });

                return true;

            }

            if (Transactions.Of(id)?.PeerOf(peer).TransactionId16 is not UInt64 transactionId16)
            {
                Log.Warning($"The {Message.Kind} of transaction {id} is let go: {peer} never gave it an id.", "ocpp", "transactions");

                if (Message.Kind == StopTransactionKind)
                    EndTold(id, peer);

                return true;
            }

            if (Message.Kind == MeterValuesKind)
            {

                var sampled = await OCPPv1_6.CP.IChargePointNodeExtensions.SendMeterValues(
                                        Node,
                                        OCPPv1_6.Connector_Id.Parse(payload["evse"]!.Value<Byte>()),
                                        SampledValues16(payload, timestamp),
                                        OCPPv1_6.Transaction_Id.Parse(transactionId16.ToString(CultureInfo.InvariantCulture)),
                                        Destination: SourceRouting.To(Destination)
                                    );

                return sampled.Result.ResultCode == ResultCode.OK;

            }

            var stop  = Enum.TryParse<TransactionStop>(payload["stopReason"]?.Value<String>(), out var why) ? why : TransactionStop.Local;

            var data  = payload["ocmf"]?.Value<String>() is String document
                            ? new[] {
                                  new OCPPv1_6.MeterValue(
                                      timestamp,
                                      [
                                          new OCPPv1_6.SampledValue(
                                              document,
                                              Context:    OCPPv1_6.ReadingContexts.TransactionEnd,
                                              Format:     OCPPv1_6.ValueFormats.SignedData,
                                              Measurand:  OCPPv1_6.Measurands.EnergyActiveImportRegister,
                                              Unit:       OCPPv1_6.UnitsOfMeasure.Wh
                                          )
                                      ]
                                  )
                              }
                            : null;

            var stopped = await OCPPv1_6.CP.IChargePointNodeExtensions.SendStopTransactionNotification(
                                    Node,
                                    OCPPv1_6.Transaction_Id.Parse(transactionId16.ToString(CultureInfo.InvariantCulture)),
                                    timestamp,
                                    WattHour.FromWh(meter_Wh),
                                    IdTag:            stop == TransactionStop.Local ? idTag : null,
                                    // OCPP 1.6 has no reason for a limit reached:
                                    // the energy or the time of a charging ticket
                                    // ends it as "Other".
                                    Reason:           stop switch {
                                                          TransactionStop.Local               => OCPPv1_6.Reasons.Local,
                                                          TransactionStop.Remote              => OCPPv1_6.Reasons.Remote,
                                                          TransactionStop.ImmediateReset      => OCPPv1_6.Reasons.HardReset,
                                                          TransactionStop.PowerLoss           => OCPPv1_6.Reasons.PowerLoss,
                                                          TransactionStop.EnergyLimitReached  => OCPPv1_6.Reasons.Other,
                                                          TransactionStop.TimeLimitReached    => OCPPv1_6.Reasons.Other,
                                                          _                                   => OCPPv1_6.Reasons.Other
                                                      },
                                    TransactionData:  data,
                                    Destination:      SourceRouting.To(Destination)
                                );

            if (stopped.Result.ResultCode != ResultCode.OK)
                return false;

            EndTold(id, peer);

            return true;

        }

        #endregion

        #region (private) EndTold(TransactionId, Peer)

        /// <summary>
        /// The end of a transaction was taken by the back end it is owned by:
        /// nothing more is told of it, and it is let go of. Kept, it would be
        /// written anew with every change of every other transaction, for the
        /// thirty days a queue may hold a message.
        /// </summary>
        private void EndTold(String  TransactionId,
                             String  Peer)
        {
            try
            {
                lock (transactionsLock)
                    if (Transactions.Of(TransactionId) is { EndQueued: true } transaction && transaction.Owner == Peer)
                        Transactions.Forget(TransactionId, TimeProvider.GetUtcNow());
            }
            catch (Exception e)
            {
                Log.Warning($"Transaction {TransactionId}, whose end {Peer} took, could not be let go of: {e.Message}", "ocpp", "transactions");
            }
        }

        #endregion

        #region (private) Counted(TransactionId, Peer, Change)

        /// <summary>
        /// Keep what a back end answered of a transaction with what is counted
        /// for it.
        /// </summary>
        private void Counted(String                                     TransactionId,
                             String                                     Peer,
                             Func<TransactionPeer, TransactionPeer>     Change)
        {
            try
            {
                lock (transactionsLock)
                    Transactions.Change(TransactionId, current => current.WithPeer(Peer, Change(current.PeerOf(Peer))), TimeProvider.GetUtcNow());
            }
            catch (Exception e)
            {
                Log.Warning($"What {Peer} answered of transaction {TransactionId} could not be kept: {e.Message}", "ocpp", "transactions");
            }
        }

        #endregion

    }

}
