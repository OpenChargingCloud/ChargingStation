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

using System.Collections.Concurrent;

using Newtonsoft.Json.Linq;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Transactions;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// A web payment the CSMS takes: somebody scanned the code on the display
    /// and pays on the CSMS's payment page, and the CSMS tells this station
    /// how it goes - NotifyWebPaymentStarted while they pay,
    /// NotifyWebPaymentFailed where it came to nothing, RequestStartTransaction
    /// once it is paid, RequestStopTransaction when they stop on their phone.
    /// Over OCPP 1.6 the same, as RemoteStartTransaction and
    /// RemoteStopTransaction, and the two notifications as DataTransfers of
    /// the vendor "cloud.charging.open".
    /// </summary>
    /// <remarks>
    /// <para>
    /// What starts is a session of this station like any other - at the
    /// display, in the transactions, at the meter -, paid for on the spot and
    /// so an AdHoc one, started by the CSMS and so told as a RemoteStart with
    /// the CSMS's remoteStartId. The OCPP node keeps no session of its own
    /// beside it: it hands these requests to this station and says what this
    /// station answers.
    /// </para>
    /// <para>
    /// While somebody pays, the EVSE is theirs: the display says a payment is
    /// in progress and shows no code to pay with, and a card, a local app and
    /// a payment at the screen are turned away there - until the CSMS starts
    /// the charge, says the payment failed, or the time it gave runs out.
    /// What it gave is kept in memory only: a station that restarts in the
    /// middle of a payment has forgotten it, and the CSMS, whose payment it
    /// is, starts or lets go as it would have.
    /// </para>
    /// <para>
    /// A limit of cost a RequestStartTransaction carries is written down and
    /// not counted against: this station has no tariff to count with. The
    /// CSMS, which holds the money, ends the charge where it must.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// Until when somebody is paying for an EVSE, by EVSE.
        /// </summary>
        private readonly ConcurrentDictionary<Byte, DateTimeOffset> payingFor = [];

        #endregion


        #region (private) AttachWebPayments(ChargingStation)

        /// <summary>
        /// Answer what the CSMS says of its web payments, over OCPP 2.1.
        /// </summary>
        private void AttachWebPayments(OCPPv2_1.CS.TestChargingStationNode ChargingStation)
        {

            ChargingStation.OnNotifyWebPaymentStartedByOwner = (request, cancellationToken) => {

                PaymentStarted(request.EVSEId.Value, request.Timeout);

                return Task.FromResult<OCPPv2_1.CS.NotifyWebPaymentStartedResponse?>(
                           new OCPPv2_1.CS.NotifyWebPaymentStartedResponse(request)
                       );

            };

            ChargingStation.OnNotifyWebPaymentFailedByOwner = (request, cancellationToken) => {

                var known = PaymentFailed(request.EVSEId.Value, request.ErrorMessage?.ToString());

                return Task.FromResult<OCPPv2_1.DataTransferResponse?>(
                           new OCPPv2_1.DataTransferResponse(
                               request,
                               known
                                   ? OCPPv2_1.DataTransferStatus.Accepted
                                   : OCPPv2_1.DataTransferStatus.Rejected
                           )
                       );

            };

            ChargingStation.OnRequestStartTransactionByOwner = (request, cancellationToken) => {

                var started = RemoteStart(
                                  request.EVSEId?.Value,
                                  request.IdToken,
                                  request.RequestStartTransactionRequestId.Value,
                                  request.TransactionLimits,
                                  out var transactionId,
                                  out var why
                              );

                return Task.FromResult<OCPPv2_1.CS.RequestStartTransactionResponse?>(
                           new OCPPv2_1.CS.RequestStartTransactionResponse(
                               request,
                               started
                                   ? OCPPv2_1.RequestStartStopStatus.Accepted
                                   : OCPPv2_1.RequestStartStopStatus.Rejected,
                               started
                                   ? OCPPv2_1.Transaction_Id.Parse(transactionId!)
                                   : null,
                               started
                                   ? null
                                   : new OCPPv2_1.StatusInfo("Rejected", why)
                           )
                       );

            };

            // The ad hoc tariff of the payment page, for the display - and
            // taken away, and asked for.
            ChargingStation.OnSetDefaultTariffByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv2_1.CS.SetDefaultTariffResponse?>(
                    SetDefaultTariff(request)
                );

            ChargingStation.OnClearTariffsByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv2_1.CS.ClearTariffsResponse?>(
                    ClearTariffs(request)
                );

            ChargingStation.OnGetTariffsByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv2_1.CS.GetTariffsResponse?>(
                    GetTariffs(request)
                );

            // A new tariff for a running transaction, from now on: a reading
            // at once (ChargingStation.TariffChanges.cs).
            ChargingStation.OnChangeTransactionTariffByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv2_1.CS.ChangeTransactionTariffResponse?>(
                    ChangeTransactionTariff(request)
                );

            ChargingStation.OnRequestStopTransactionByOwner = (request, cancellationToken) => {

                var stopped = RemoteStop(request.TransactionId.ToString(), out var why);

                return Task.FromResult<OCPPv2_1.CS.RequestStopTransactionResponse?>(
                           new OCPPv2_1.CS.RequestStopTransactionResponse(
                               request,
                               stopped
                                   ? OCPPv2_1.RequestStartStopStatus.Accepted
                                   : OCPPv2_1.RequestStartStopStatus.Rejected,
                               stopped
                                   ? null
                                   : new OCPPv2_1.StatusInfo("Rejected", why)
                           )
                       );

            };

        }

        #endregion

        #region (private) AttachWebPayments16(ChargePoint)

        /// <summary>
        /// The vendor of the DataTransfers a CSMS tells of its web payments
        /// with, over OCPP 1.6.
        /// </summary>
        public const String WebPaymentVendor = "cloud.charging.open";

        /// <summary>
        /// Answer what the CSMS says of its web payments, over OCPP 1.6: the
        /// connector is the EVSE, as everywhere in this station.
        /// </summary>
        private void AttachWebPayments16(OCPPv1_6.TestChargePointNode ChargePoint)
        {

            ChargePoint.OnDataTransferByOwner = (request, cancellationToken) => {

                // Any other DataTransfer is the node's to answer.
                if (request.VendorId.TextId != WebPaymentVendor)
                    return Task.FromResult<OCPPv1_6.DataTransferResponse?>(null);

                var data       = request.Data as JObject;
                var connector  = data?["connectorId"]?.Type == JTokenType.Integer
                                     ? data["connectorId"]!.Value<Int64>()
                                     : -1;

                var known      = connector > 0 && request.MessageId?.TextId switch {

                                     "NotifyWebPaymentStarted"  => PaymentStarted(
                                                                       (UInt64) connector,
                                                                       TimeSpan.FromSeconds(data?["timeout"]?.Type == JTokenType.Integer
                                                                                                ? data["timeout"]!.Value<Int64>()
                                                                                                : 0)
                                                                   ),

                                     "NotifyWebPaymentFailed"   => PaymentFailed(
                                                                       (UInt64) connector,
                                                                       data?["errorMessage"] is JObject message
                                                                           ? org.GraphDefined.Vanaheimr.Illias.I18NString.Parse(message)?.ToString()
                                                                           : data?["errorMessage"]?.Type == JTokenType.String ? data["errorMessage"]!.Value<String>() : null
                                                                   ),

                                     _                          => (Boolean?) null

                                 } is true;

                return Task.FromResult<OCPPv1_6.DataTransferResponse?>(
                           new OCPPv1_6.DataTransferResponse(
                               request,
                               request.MessageId?.TextId is "NotifyWebPaymentStarted" or "NotifyWebPaymentFailed"
                                   ? known
                                         ? OCPPv1_6.DataTransferStatus.Accepted
                                         : OCPPv1_6.DataTransferStatus.Rejected
                                   : OCPPv1_6.DataTransferStatus.UnknownMessageId
                           )
                       );

            };

            ChargePoint.OnRemoteStartTransactionByOwner = (request, cancellationToken) => {

                var started = RemoteStart(
                                  request.ConnectorId?.Value,
                                  new OCPPv2_1.IdToken(request.IdTag.ToString(), OCPPv2_1.IdTokenType.Central),
                                  null,
                                  null,
                                  out _,
                                  out _
                              );

                return Task.FromResult<OCPPv1_6.CP.RemoteStartTransactionResponse?>(
                           new OCPPv1_6.CP.RemoteStartTransactionResponse(
                               request,
                               started
                                   ? OCPPv1_6.RemoteStartStopStatus.Accepted
                                   : OCPPv1_6.RemoteStartStopStatus.Rejected
                           )
                       );

            };

            // The ad hoc tariff of the payment page, for the display and the
            // tariff text of the meter: SetDefaultTariff of OCPP 2.1 as a
            // message of its own (ChargingStation.Tariffs.cs).
            ChargePoint.OnSetDefaultTariffByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv1_6.CP.SetDefaultTariffResponse?>(
                    SetDefaultTariff16(request)
                );

            // A new tariff for a running transaction, from now on: the message
            // of its own of OCPP 1.6 here (ChargingStation.TariffChanges.cs).
            ChargePoint.OnChangeTransactionTariffByOwner = async (request, cancellationToken) =>

                ChangeTransactionTariff16(request, await RunningAs16(request.TransactionId.Value, cancellationToken));

            ChargePoint.OnRemoteStopTransactionByOwner = async (request, cancellationToken) => {

                // The CSMS says the transaction by the id it gave it when it
                // answered StartTransaction.
                var id       = request.TransactionId.Value;
                var running  = await RunningAs16(id, cancellationToken);

                var stopped  = running is not null && RemoteStop(running.Id, out _);

                if (running is null)
                    Log.Notice($"The CSMS asked to stop transaction {id}: none such is running.", "ocpp", "transactions");

                return new OCPPv1_6.CP.RemoteStopTransactionResponse(
                           request,
                           stopped
                               ? OCPPv1_6.RemoteStartStopStatus.Accepted
                               : OCPPv1_6.RemoteStartStopStatus.Rejected
                       );

            };

        }

        #endregion


        #region PaymentStarted(EVSEId, Timeout)

        /// <summary>
        /// Somebody pays for an EVSE on the CSMS's page: it is theirs for as
        /// long as the CSMS gives them.
        /// </summary>
        /// <param name="EVSEId">The EVSE paid for.</param>
        /// <param name="Timeout">How long the CSMS waits for the payment.</param>
        /// <returns>Whether this station has that EVSE.</returns>
        public Boolean PaymentStarted(UInt64    EVSEId,
                                      TimeSpan  Timeout)
        {

            if (EVSEId is 0 or > Byte.MaxValue || EVSEs.FirstOrDefault(evse => evse.Id == EVSEId) is null)
            {
                Log.Notice($"The CSMS says somebody pays for EVSE {EVSEId}, which this station does not have.", "webpayment", "ocpp");
                return false;
            }

            // A minute where the CSMS says nothing, or nothing that makes sense:
            // long enough to pay, short enough that a payment the CSMS forgot
            // does not hold the EVSE for long.
            var timeout = Timeout > TimeSpan.Zero && Timeout <= TimeSpan.FromHours(1)
                              ? Timeout
                              : TimeSpan.FromMinutes(1);

            payingFor[(Byte) EVSEId] = TimeProvider.GetUtcNow() + timeout;

            Log.Notice($"Somebody pays for EVSE {EVSEId} on the CSMS's page: it is held for them for {timeout.TotalSeconds:F0} s.", "webpayment", "ocpp", "kiosk");

            return true;

        }

        #endregion

        #region PaymentFailed(EVSEId, Message)

        /// <summary>
        /// The payment for an EVSE came to nothing: it is free again.
        /// </summary>
        /// <param name="EVSEId">The EVSE.</param>
        /// <param name="Message">What the CSMS said of it, if anything.</param>
        /// <returns>Whether this station has that EVSE.</returns>
        public Boolean PaymentFailed(UInt64   EVSEId,
                                     String?  Message)
        {

            if (EVSEId is 0 or > Byte.MaxValue || EVSEs.FirstOrDefault(evse => evse.Id == EVSEId) is null)
                return false;

            var held = payingFor.TryRemove((Byte) EVSEId, out _);

            Log.Notice(
                $"The payment for EVSE {EVSEId} came to nothing{(String.IsNullOrWhiteSpace(Message) ? "" : $" ({Message})")}" +
                (held ? ": it is free again." : "."),
                "webpayment", "ocpp", "kiosk"
            );

            return true;

        }

        #endregion

        #region (private) PaymentPendingAt(EVSEId, Now)

        /// <summary>
        /// Whether somebody is paying for that EVSE right now.
        /// </summary>
        private Boolean PaymentPendingAt(Byte            EVSEId,
                                         DateTimeOffset  Now)
        {

            if (!payingFor.TryGetValue(EVSEId, out var until))
                return false;

            if (until > Now)
                return true;

            // Run out: the CSMS gave up on it, or forgot to say.
            if (payingFor.TryRemove(new KeyValuePair<Byte, DateTimeOffset>(EVSEId, until)))
                Log.Notice($"The payment for EVSE {EVSEId} ran out without a word from the CSMS: it is free again.", "webpayment", "kiosk");

            return false;

        }

        /// <summary>
        /// Why nobody but who pays may start at that EVSE now, or null where
        /// anybody may.
        /// </summary>
        private String? WhilePaying(Byte            EVSEId,
                                    DateTimeOffset  Now)

            => PaymentPendingAt(EVSEId, Now)
                   ? $"Somebody is paying for EVSE {EVSEId} right now."
                   : null;

        /// <summary>
        /// What the display shows of a payment in progress at an EVSE.
        /// </summary>
        private JObject? PaymentJSON(Byte            EVSEId,
                                     DateTimeOffset  Now)

            => PaymentPendingAt(EVSEId, Now) && payingFor.TryGetValue(EVSEId, out var until)
                   ? new JObject(new JProperty("until", until.ToString("o")))
                   : null;

        #endregion


        #region RemoteStart(EVSEId, IdToken, RemoteStartId, Limits, out TransactionId, out Why)

        /// <summary>
        /// The CSMS starts a session: after a payment for that EVSE an AdHoc
        /// one, a Remote one otherwise.
        /// </summary>
        /// <param name="EVSEId">The EVSE; OCPP lets the station choose where none is given, and this one does not.</param>
        /// <param name="IdToken">The token the CSMS starts it with.</param>
        /// <param name="RemoteStartId">The CSMS's id of the start, told back with the transaction - none over OCPP 1.6.</param>
        /// <param name="Limits">What the CSMS limits it to, if anything.</param>
        /// <param name="TransactionId">The transaction it is.</param>
        /// <param name="Why">Why nothing started.</param>
        public Boolean RemoteStart(UInt64?                       EVSEId,
                                   OCPPv2_1.IdToken              IdToken,
                                   UInt64?                       RemoteStartId,
                                   OCPPv2_1.TransactionLimits?   Limits,
                                   out String?                   TransactionId,
                                   out String?                   Why)
        {

            TransactionId = null;

            Why = EVSEId is not UInt64 asked
                      ? "This station starts only where it is told which EVSE."
                      : asked is 0 or > Byte.MaxValue || EVSEs.FirstOrDefault(evse => evse.Id == asked) is null
                            ? $"This station has no EVSE {asked}."
                            : null;

            if (Why is not null)
            {
                Log.Notice($"The CSMS asked to start a session: {Why}", "ocpp", "transactions");
                return false;
            }

            var evseId  = (Byte) EVSEId!.Value;
            var evse    = EVSEs.First(candidate => candidate.Id == evseId);
            var now     = TimeProvider.GetUtcNow();

            // The payment the CSMS told of, where there was one: its EVSE is
            // held for exactly this start.
            var paid    = PaymentPendingAt(evseId, now);

            var reservation = cs02.ReservationOf(OCPPv2_1.EVSE_Id.Parse(evseId));

            Why = !evse.Operative
                      ? $"EVSE {evseId} is out of service."
                      : WhyNoSessionStarts() is String notNow
                            ? notNow
                            : sessions.ContainsKey(evseId)
                                  ? $"EVSE {evseId} is already charging."
                                  : reservation is not null && !reservation.Admits(IdToken)
                                        ? $"EVSE {evseId} is reserved until {InLocalTime(reservation.ExpiryDate):HH:mm}."
                                        : null;

            if (Why is not null)
            {
                Log.Notice($"The CSMS asked to start a session at EVSE {evseId}: {Why}", "ocpp", "transactions");
                return false;
            }

            var method = paid ? AuthorizationMethod.AdHoc : AuthorizationMethod.Remote;

            if (!sessions.TryAdd(evseId, new ChargingSession(
                                             evseId,
                                             method,
                                             IdToken.Value,
                                             null,
                                             now
                                         )))
            {
                Why = $"EVSE {evseId} is already charging.";
                return false;
            }

            payingFor.TryRemove(evseId, out _);

            SetCharging(evseId, true);
            SessionBegan(evseId, RemoteStartId);

            TransactionId = Transactions.RunningAt(evseId)?.Id;

            if (Limits is not null)
                Log.Info(
                    $"EVSE {evseId}: the CSMS limits the session to {Limits.ToJSON().ToString(Newtonsoft.Json.Formatting.None)}; " +
                    "a cost is not counted here, this station has no tariff.",
                    "ocpp", "transactions"
                );

            Log.Notice(
                paid
                    ? $"A web payment started a session at EVSE {evseId}, as the CSMS asked."
                    : $"The CSMS started a session at EVSE {evseId}.",
                "ocpp", "transactions", "kiosk"
            );

            if (TransactionId is null)
            {
                // The session runs; what is not there is the transaction the
                // CSMS is to be told of - see TransactionBegan's log.
                Why = "The session started, but its transaction could not be kept.";
                return false;
            }

            Why = null;
            return true;

        }

        #endregion

        #region (private) RunningAs16(TransactionId, CancellationToken)

        /// <summary>
        /// How long a RemoteStopTransaction of OCPP 1.6 waits for the answer
        /// to a StartTransaction that is still out: the CSMS may stop a
        /// transaction as soon as it answered its start - before this station
        /// has taken that answer in and knows the id it gave.
        /// </summary>
        public static readonly TimeSpan StartAnswerPatience = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The running transaction a CSMS of OCPP 1.6 gave the given id: where
        /// none has it yet while a start still waits for its answer, once that
        /// answer came, for at most StartAnswerPatience.
        /// </summary>
        private async Task<StationTransaction?> RunningAs16(UInt64             TransactionId,
                                                            CancellationToken  CancellationToken)
        {

            var waited = System.Diagnostics.Stopwatch.StartNew();

            while (true)
            {

                var running = Transactions.Running;

                if (running.FirstOrDefault(transaction => transaction.Peers.Values.Any(peer => peer.TransactionId16 == TransactionId)) is StationTransaction found)
                    return found;

                var startOut = running.Any(transaction => transaction.Peers.Values.Any(peer => peer.StartQueued && peer.TransactionId16 is null));

                if (!startOut || waited.Elapsed > StartAnswerPatience || CancellationToken.IsCancellationRequested)
                    return null;

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }

            }

        }

        #endregion

        #region RemoteStop(TransactionId, out Why)

        /// <summary>
        /// The CSMS stops a transaction: the session it is ends.
        /// </summary>
        /// <param name="TransactionId">The transaction.</param>
        /// <param name="Why">Why nothing stopped.</param>
        public Boolean RemoteStop(String       TransactionId,
                                  out String?  Why)
        {

            if (Transactions.Of(TransactionId) is not { IsRunning: true } transaction)
            {
                Why = $"No transaction {TransactionId} is running here.";
                Log.Notice($"The CSMS asked to stop transaction {TransactionId}: none such is running.", "ocpp", "transactions");
                return false;
            }

            if (!sessions.TryRemove(transaction.EVSE, out var ended))
            {
                Why = $"Nothing is charging at EVSE {transaction.EVSE}.";
                return false;
            }

            SetCharging(transaction.EVSE, false);
            SessionEnded(transaction.EVSE, TransactionStop.Remote);

            Log.Notice(
                $"The CSMS stopped the session at EVSE {transaction.EVSE} after {(TimeProvider.GetUtcNow() - ended.StartedAt).TotalSeconds:F0} s (transaction {TransactionId}).",
                "ocpp", "transactions", "kiosk"
            );

            Why = null;
            return true;

        }

        #endregion

    }

}
