/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.Serving;
using cloud.charging.open.protocols.OCPP.Node;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Transactions;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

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
    /// told. In OCPP 1.6 that value is the SignedMeterValueType of OCPP 2.x
    /// as JSON, after the OCA paper "Signed Meter Values in OCPP" (v1.0,
    /// 2025-02-10): the document in base64, and the meter's public key as
    /// the paper encodes it, unless PublicKeyWithSignedMeterValue is Never.
    /// In OCPP 2.1 the document of the signedMeterValue is in base64 too, as
    /// OCPP 2.1 and the paper say, and the key goes with it in the same form
    /// and under the same setting - OCPPCommCtrlr's there.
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
        public TransactionStore        Transactions            { get; }

        /// <summary>
        /// Where a back end told copies of a transaction said something else
        /// of its token than the owner, kept for thirty days.
        /// </summary>
        public TokenStatusDifferences  TokenStatusDifferences  { get; }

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

                    // Copies, to every other back end that may be told them
                    // now: a back end allowed them later gets none of this
                    // transaction, as its first message of one is always its
                    // start (Node-Connections-Concept.md 3.6.10, point 6).
                    foreach (var (peer, connection) in CopiesFor(owner?.Peer))
                        QueueStart(transaction.Id, peer, connection);

                    // Its meter values while it runs, where the station is set
                    // to tell them - see ChargingStation.MeterValues.cs.
                    StartSampling(transaction);

                }

                var copies = Transactions.Of(transaction.Id)?.Copies.ToArray() ?? [];

                Log.Info(
                    (owner is null
                         ? $"EVSE {EVSEId}: transaction {transaction.Id} began; this station has no back end to tell."
                         : $"EVSE {EVSEId}: transaction {transaction.Id} began, owned by {owner.Value.Peer}.") +
                    (copies.Length > 0
                         ? $" Copies go to {String.Join(", ", copies)}."
                         : ""),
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

                    // And to every back end told copies of it.
                    foreach (var copy in Transactions.Of(transaction.Id)?.Copies.ToArray() ?? [])
                        if (CopyConnectionOf(transaction.Id, copy) is ConnectionEntry copyConnection)
                            QueueEnd(transaction.Id, copy, copyConnection);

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
        /// <remarks>
        /// The peer whose role is the primary's. Where none is, the back end in
        /// charge of a node of a version by its oldest connection - of OCPP 2.1
        /// first, as everywhere in this station. With a station connected over
        /// both versions - a migration from OCPP 1.6 to 2.1 -, the node of the
        /// other version has a back end in charge of it as well, which is no
        /// owner of a transaction: it is told copies, where it may.
        /// </remarks>
        private (String Peer, ConnectionEntry Connection)? PrimaryNow()
        {

            ConnectionEntry? inCharge21 = null;
            ConnectionEntry? inCharge16 = null;

            foreach (var connection in Connections.Connections)
            {

                if (connection.Use != ConnectionUse.OCPP || !IsPrimary(connection))
                    continue;

                if (Connections.PeerOf(connection.Id) is PeerEntry { Role: PeerRole.Primary } primary)
                    return (primary.Id, connection);

                if (connection.OCPPVersion == OCPPVersion.OCPP1_6)
                    inCharge16 ??= connection;
                else
                    inCharge21 ??= connection;

            }

            return (inCharge21 ?? inCharge16) is ConnectionEntry inCharge
                       ? (Connections.PeerOf(inCharge.Id)?.Id ?? inCharge.Id, inCharge)
                       : null;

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

        #region (private) CopiesFor(Owner) / CopyConnectionOf(TransactionId, Peer)

        /// <summary>
        /// The back ends that are told copies of a transaction beginning now,
        /// with the connection each is told over: every peer over OCPP but its
        /// owner whose rights let it be sent the start of a transaction in the
        /// version it speaks - a TransactionEvent of OCPP 2.1, a StartTransaction
        /// of OCPP 1.6 -, as the presets of a successor and an observer do
        /// (Node-Connections-Concept.md 3.6.2 and 3.6.10, round T2). A peer that
        /// is turned off gets none.
        /// </summary>
        /// <remarks>
        /// Asked quietly: a peer that may not be told copies is no refusal to be
        /// said in the log at every transaction. The gate of its queue asks
        /// again when a copy is queued for it.
        /// </remarks>
        /// <param name="Owner">The owner of the transaction, which is told of it as its owner.</param>
        private IReadOnlyList<(String Peer, ConnectionEntry Connection)> CopiesFor(String? Owner)
        {

            var copies   = new List<(String, ConnectionEntry)>();
            var catalog  = ConnectingOf(ConnectionUse.OCPP).Actions;

            foreach (var peer in Connections.Peers)
            {

                if (peer.Id == Owner || !peer.Enabled)
                    continue;

                var connections = ConnectionsOf(peer.Id);

                if (connections.Count == 0)
                    continue;

                var connection  = connections[0];
                var start       = connection.OCPPVersion == OCPPVersion.OCPP1_6
                                      ? StartTransactionKind
                                      : TransactionEventKind;

                if (Connections.PeerProfileOf(peer).WhyNot(catalog, start, null, MessageDirection.Out, connection.Id, peer.Id) is null)
                    copies.Add((peer.Id, connection));

            }

            return copies;

        }

        /// <summary>
        /// The connection a back end told copies of a transaction is told the
        /// rest over; null where it is no longer a peer of this station - then
        /// the rest of the transaction is dropped for it. Called with the
        /// transactions locked.
        /// </summary>
        private ConnectionEntry? CopyConnectionOf(String  TransactionId,
                                                  String  Peer)
        {

            var connections = ConnectionsOf(Peer);

            if (connections.Count > 0)
                return connections[0];

            DropFor(TransactionId, Peer, "it is no longer a peer of this station");

            return null;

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
        /// its own otherwise - which waits until that back end accepted this
        /// station, as the primary's does: a back end is sent nothing but the
        /// BootNotification before (EVQI Transport 11.4.1). See
        /// <see cref="WhenAccepted"/>, which lets it go.
        /// </summary>
        private NetworkingNode_Id? DestinationOf(ConnectionEntry Connection)
        {

            if (IsPrimary(Connection))
                return null;

            var destination = NextHopOf(Connection);

            if (RegistrationOf(NodeOf(Connection), Connection).State != RegistrationState.Accepted)
                HoldQueueOf(Connection, destination, true);

            return destination;

        }

        /// <summary>
        /// Let the queue of a back end other than the primary wait, or go again.
        /// </summary>
        private void HoldQueueOf(ConnectionEntry    Connection,
                                 NetworkingNode_Id  Destination,
                                 Boolean            Held)
        {
            if (Connection.OCPPVersion == OCPPVersion.OCPP1_6)
                cs01.HoldOfflineQueueFor(Destination, Held);
            else
                cs02.HoldOfflineQueueFor(Destination, Held);
        }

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

        #region (private) SignedValue16(Document, PublicKey)

        /// <summary>
        /// The signed value of OCPP 1.6 after the OCA paper "Signed Meter Values
        /// in OCPP" (v1.0, 2025-02-10): the SignedMeterValueType of OCPP 2.x as
        /// JSON - the OCMF document in base64, and the public key of the meter
        /// as "oca:base16:asn1:..." in base64, where it said one and
        /// PublicKeyWithSignedMeterValue is not Never.
        /// </summary>
        /// <param name="Document">The OCMF document.</param>
        /// <param name="PublicKey">The meter's public key, as hex.</param>
        private String SignedValue16(String   Document,
                                     String?  PublicKey)

            => new OCPPv1_6.SignedMeterValue(
                   SignedMeterData:  Base64Of(Document),
                   EncodingMethod:   "OCMF",
                   PublicKey:        KeyToSend(PublicKey)
               ).ToValue();

        #endregion

        #region (private static) Base64Of(Document)

        /// <summary>
        /// A signed document as signedMeterData has it, in OCPP 1.6 after the
        /// OCA paper and in OCPP 2.1 alike: its UTF-8 bytes in base64.
        /// </summary>
        /// <param name="Document">The OCMF document.</param>
        private static String Base64Of(String Document)

            => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Document));

        #endregion

        #region (private) KeyToSend(PublicKey)

        /// <summary>
        /// The public key of the meter as it goes with a signed value, in OCPP
        /// 1.6 and 2.1 alike: as the OCA paper "Signed Meter Values in OCPP"
        /// (v1.0, 2025-02-10) encodes it - "oca:base16:asn1:..." in base64 -,
        /// or none where the meter said none or PublicKeyWithSignedMeterValue
        /// is Never. The station sends signed values with the end of a session
        /// alone, so OncePerTransaction and EveryMeterValue send the same.
        /// </summary>
        /// <param name="PublicKey">The meter's public key, as hex.</param>
        private String? KeyToSend(String? PublicKey)

            => MeterPublicKeyWith != "Never" && !String.IsNullOrWhiteSpace(PublicKey)
                   ? OCPPv1_6.OCAPublicKey.Encode(PublicKey)
                   : null;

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

            if (DroppedFor(id, peer))
                return true;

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
                                                                           ? new OCPPv2_1.SignedMeterValue(Base64Of(document), "OCMF", PublicKey: KeyToSend(payload["publicKey"]?.Value<String>()))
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
                return started && RefusedByACopy(id, peer, response.Result.ResultCode);

            if (started && response.IdTokenInfo is not null)
            {
                Counted(id, peer, counted => counted with { TokenStatus = response.IdTokenInfo.Status.ToString() });
                CompareTokenStatus(id);
            }

            // A limit in the answer of the owner: kept to from now on, as
            // OCPP 2.1 lets the CSMS raise it while the transaction runs. The
            // answers to the copies are not acted on.
            if ((started || updated)                                         &&
                response.TransactionLimits is OCPPv2_1.TransactionLimits limits &&
                Transactions.Of(id) is StationTransaction { Owner: String owner } &&
                owner == peer                                                &&
                Transactions.RunningAt(evse)?.Id == id                         &&
                sessions.TryGetValue(evse, out var running))
            {
                LimitsOfTheCSMS(evse, running, limits);
            }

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

            if (DroppedFor(id, peer))
                return true;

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
                    return RefusedByACopy(id, peer, started.Result.ResultCode);

                Counted(id, peer, counted => counted with {
                                                 TransactionId16  = started.TransactionId.Value,
                                                 TokenStatus      = started.IdTagInfo.Status.ToString()
                                             });

                CompareTokenStatus(id);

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
                                              SignedValue16(document, payload["publicKey"]?.Value<String>()),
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

        #region (private) EndTold(TransactionId, Peer) / DropFor(TransactionId, Peer, Why) / DroppedFor(TransactionId, Peer)

        /// <summary>
        /// The end of a transaction was taken by a back end - its owner, or one
        /// told copies of it. Once nothing of it waits for any back end any
        /// more, it is let go of: kept, it would be written anew with every
        /// change of every other transaction, for the thirty days a queue may
        /// hold a message.
        /// </summary>
        private void EndTold(String  TransactionId,
                             String  Peer)
        {
            try
            {
                lock (transactionsLock)
                {
                    Transactions.Change(TransactionId, current => current.WithPeer(Peer, current.PeerOf(Peer) with { EndTold = true }), TimeProvider.GetUtcNow());
                    LetGoWhereDone(TransactionId);
                }
            }
            catch (Exception e)
            {
                Log.Warning($"Transaction {TransactionId}, whose end {Peer} took, could not be let go of: {e.Message}", "ocpp", "transactions");
            }
        }

        /// <summary>
        /// Nothing more of a transaction is told to a back end told copies of
        /// it: it refused its start, or is no longer a peer of this station
        /// (Node-Connections-Concept.md 3.6.10, point 7). What still waits for
        /// it in its queue is let go when it comes to be sent.
        /// </summary>
        private void DropFor(String  TransactionId,
                             String  Peer,
                             String  Why)
        {
            try
            {
                lock (transactionsLock)
                {

                    if (Transactions.Of(TransactionId) is not StationTransaction transaction ||
                        transaction.PeerOf(Peer).Dropped is not null)
                        return;

                    Transactions.Change(TransactionId, current => current.WithPeer(Peer, current.PeerOf(Peer) with { Dropped = Why }), TimeProvider.GetUtcNow());

                    Log.Notice($"Transaction {TransactionId} of EVSE {transaction.EVSE}: nothing more of it is told to {Peer}, which was told copies of it: {Why}.", "ocpp", "transactions");

                    LetGoWhereDone(TransactionId);

                }
            }
            catch (Exception e)
            {
                Log.Warning($"Transaction {TransactionId} could not be dropped for {Peer}: {e.Message}", "ocpp", "transactions");
            }
        }

        /// <summary>
        /// Whether the rest of a transaction was dropped for the given back end:
        /// a message of it still in that back end's queue is let go.
        /// </summary>
        private Boolean DroppedFor(String  TransactionId,
                                   String  Peer)

            => Transactions.Of(TransactionId)?.PeerOf(Peer).Dropped is not null;

        /// <summary>
        /// Let go of an ended transaction once every back end it was queued
        /// for took its end, had it dropped, or is no longer a peer of this
        /// station. Called with the transactions locked.
        /// </summary>
        private void LetGoWhereDone(String TransactionId)
        {

            if (Transactions.Of(TransactionId) is not { EndQueued: true } transaction)
                return;

            if (transaction.Peers.All(peer => peer.Value.IsDone || ConnectionsOf(peer.Key).Count == 0))
                Transactions.Forget(TransactionId, TimeProvider.GetUtcNow());

        }

        #endregion

        #region (private) RefusedByACopy(TransactionId, Peer, ResultCode)

        /// <summary>
        /// A back end did not take the start of a transaction. Its owner is
        /// asked again, as long as its queue holds it. A back end told copies
        /// that refused it has the rest of the transaction dropped for it, and
        /// the start is let go (Node-Connections-Concept.md 3.6.10, point 7):
        /// it would otherwise hold up its queue. Answers whether the start is
        /// let go.
        /// </summary>
        /// <remarks>
        /// Refused is what only an answer says: it does not do the action, may
        /// not be asked it, or could not read it. A back end not reached, one
        /// that did not answer in time, and an InternalError - a back end in
        /// trouble, or a line that broke while sending - are asked again.
        /// OCPP 1.6 says FormationViolation and OccurenceConstraintViolation
        /// where OCPP 2.1 says FormatViolation and OccurrenceConstraintViolation:
        /// both are a refusal.
        /// </remarks>
        private Boolean RefusedByACopy(String      TransactionId,
                                       String      Peer,
                                       ResultCode  Code)
        {

            if (Transactions.Of(TransactionId) is not StationTransaction transaction || transaction.Owner == Peer)
                return false;

            if (!(Code == ResultCode.NotImplemented                ||
                  Code == ResultCode.NotSupported                  ||
                  Code == ResultCode.ProtocolError                 ||
                  Code == ResultCode.SecurityError                 ||
                  Code == ResultCode.FormationViolation            ||
                  Code == ResultCode.FormatViolation               ||
                  Code == ResultCode.PropertyConstraintViolation   ||
                  Code == ResultCode.OccurenceConstraintViolation  ||
                  Code == ResultCode.OccurrenceConstraintViolation ||
                  Code == ResultCode.TypeConstraintViolation       ||
                  Code == ResultCode.GenericError))
                return false;

            DropFor(TransactionId, Peer, $"it refused its start ({Code})");

            return true;

        }

        #endregion

        #region TokenStatusDifferencesJSON(Peer = null)

        /// <summary>
        /// Where the back ends told copies of the transactions said something
        /// else of a token than the owner, in the last thirty days, the newest
        /// first - of the given peer alone, where one is given.
        /// </summary>
        /// <param name="Peer">A peer, to say its differences alone.</param>
        public JObject TokenStatusDifferencesJSON(String? Peer = null)
        {

            var differences = TokenStatusDifferences.Since(TimeProvider.GetUtcNow() - TokenStatusDifferences.KeptFor).
                                                     Where(difference => Peer is null || difference.Peer == Peer || difference.Owner == Peer).
                                                     ToArray();

            return new JObject(
                       new JProperty("keptDays",     (Int32) TokenStatusDifferences.KeptFor.TotalDays),
                       new JProperty("differences",  new JArray(differences.Select(difference => difference.ToJSON())))
                   );

        }

        #endregion

        #region (override) PeerNotesOf(PeerId)

        /// <summary>
        /// Where a back end told copies of the transactions said otherwise of a
        /// token than their owner in the last thirty days: said under it on
        /// the page of the peers, the five newest in full.
        /// </summary>
        /// <param name="PeerId">The peer.</param>
        public override IReadOnlyList<PeerNote> PeerNotesOf(String PeerId)
        {

            var differences = TokenStatusDifferences.Since(TimeProvider.GetUtcNow() - TokenStatusDifferences.KeptFor).
                                                     Where(difference => String.Equals(difference.Peer, PeerId, StringComparison.OrdinalIgnoreCase)).
                                                     ToArray();

            if (differences.Length == 0)
                return [];

            var days = (Int32) TokenStatusDifferences.KeptFor.TotalDays;

            return [
                new PeerNote(
                    "tokenStatusDifferences",
                    differences.Length == 1
                        ? $"Once in the last {days} days, it said otherwise of a token than the owner of the transaction. That changed nothing."
                        : $"{differences.Length} times in the last {days} days, it said otherwise of a token than the owner of the transaction. That changed nothing.",
                    [.. differences.Take(5).Select(difference =>
                        $"{difference.At.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC, EVSE {difference.EVSE}, " +
                        $"{(difference.Token is not null ? $"token {difference.Token}" : "no token")}: " +
                        $"{difference.PeerStatus}, where '{difference.Owner}' said {difference.OwnerStatus}")],
                    $"/transactions/tokenStatusDifferences?peer={Uri.EscapeDataString(PeerId)}"
                )
            ];

        }

        #endregion

        #region (private) CompareTokenStatus(TransactionId)

        /// <summary>
        /// Compare what each back end told copies of a transaction said of its
        /// token with what its owner said, once both answered its start, and
        /// keep where they differ (Node-Connections-Concept.md 3.6.10, point
        /// 9). What a back end told copies says never acts: it is compared,
        /// and nothing else.
        /// </summary>
        private void CompareTokenStatus(String TransactionId)
        {
            try
            {
                lock (transactionsLock)
                {

                    if (Transactions.Of(TransactionId) is not StationTransaction transaction ||
                        transaction.Owner is not String owner                                   ||
                        transaction.PeerOf(owner).TokenStatus is not String ownerStatus)
                        return;

                    foreach (var copy in transaction.Copies)
                    {

                        var counted = transaction.PeerOf(copy);

                        if (counted.Compared || counted.TokenStatus is not String copyStatus)
                            continue;

                        Transactions.Change(TransactionId, current => current.WithPeer(copy, current.PeerOf(copy) with { Compared = true }), TimeProvider.GetUtcNow());

                        if (String.Equals(ownerStatus, copyStatus, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var difference = new TokenStatusDifference(
                                             TimeProvider.GetUtcNow(),
                                             transaction.Id,
                                             transaction.EVSE,
                                             transaction.TokenType,
                                             transaction.Token,
                                             owner,
                                             ownerStatus,
                                             copy,
                                             copyStatus
                                         );

                        TokenStatusDifferences.Add(difference);

                        Log.Notice($"Transaction {transaction.Id} of EVSE {transaction.EVSE}: its owner {owner} said '{ownerStatus}' of its token, {copy} said '{copyStatus}'. Kept for comparison; it changes nothing.",
                                   "ocpp", "transactions", "peers");

                    }

                }
            }
            catch (Exception e)
            {
                Log.Warning($"The token status of transaction {TransactionId} could not be compared: {e.Message}", "ocpp", "transactions");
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
