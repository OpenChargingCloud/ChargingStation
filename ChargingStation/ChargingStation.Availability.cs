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

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.EVSEs;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// What came of taking something out of service, or into it.
    /// </summary>
    public enum AvailabilityResult
    {

        /// <summary>
        /// It is so now, or was already.
        /// </summary>
        Accepted,

        /// <summary>
        /// Somebody is charging there: nobody new starts, and it is out of
        /// service once that session ended.
        /// </summary>
        Scheduled,

        /// <summary>
        /// Nothing changed.
        /// </summary>
        Rejected

    }

    /// <summary>
    /// The answer to a change of what is in service.
    /// </summary>
    /// <param name="Result">What came of it.</param>
    /// <param name="ReasonCode">Why it was rejected, as OCPP 2.1 has a code for it.</param>
    /// <param name="Why">And in words.</param>
    public sealed record AvailabilityAnswer(AvailabilityResult  Result,
                                            String?             ReasonCode   = null,
                                            String?             Why          = null);


    /// <summary>
    /// What of this charging station is in service: the station as a whole, and
    /// each of its EVSEs - and a ChangeAvailability of OCPP 2.1 and of OCPP 1.6.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two switches, and somebody can charge where both are on. The one of an
    /// EVSE is the one on the page of the EVSEs, whoever turns it. The one of
    /// the station is kept apart, as OCPP 2.1 wants it: a back end that takes
    /// the station out of service for a night and into it again leaves an EVSE
    /// out of service that somebody is repairing.
    /// </para>
    /// <para>
    /// OCPP 1.6 knows no such difference: connector 0 is "the charge point and
    /// all its connectors" there, and turns every switch.
    /// </para>
    /// <para>
    /// A switch turned is written to the configuration file first, as it stays
    /// turned across a restart, and then told to the OCPP nodes there are. They
    /// are not built anew for it: that hangs up every connection, the one the
    /// request came over among them.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// How long a back end that turns a switch waits for somebody else who is
        /// changing the configuration of this station.
        /// </summary>
        /// <remarks>
        /// Not for ever: whoever changes the EVSEs builds the OCPP nodes anew
        /// and lets go of the connections of the old ones, over one of which
        /// this may be asked.
        /// </remarks>
        private static readonly TimeSpan  WaitForOtherChanges  = TimeSpan.FromSeconds(5);

        #endregion

        #region Properties

        /// <summary>
        /// Whether this charging station is in service as a whole. Its EVSEs
        /// have a switch of their own: <see cref="IsInService(EVSEConfig)"/>.
        /// </summary>
        public Boolean  IsOperative    { get; private set; } = true;

        #endregion


        #region IsInService(EVSE)

        /// <summary>
        /// Whether somebody new may charge at an EVSE, as far as the switches
        /// go: the station and the EVSE are both in service.
        /// </summary>
        /// <param name="EVSE">One of the EVSEs of this station.</param>
        public Boolean IsInService(EVSEConfig EVSE)
            => IsOperative && EVSE.Operative;

        #endregion

        #region (private) AttachAvailability(ChargePoint, ChargingStation)

        /// <summary>
        /// Answer the ChangeAvailabilities both new OCPP nodes are sent.
        /// </summary>
        private void AttachAvailability(OCPPv1_6.TestChargePointNode         ChargePoint,
                                        OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {

            // The connector of OCPP 1.6 is the EVSE, and 0 everything.
            ChargePoint.OnChangeAvailabilityByOwner = async (request, cancellationToken) => {

                var isAll   = request.ConnectorId.Value == 0;

                var answer  = await ChangeAvailability(
                                        EVSEId:             isAll ? null : request.ConnectorId.Value,
                                        ConnectorId:        null,
                                        Operative:          request.Availability == OCPPv1_6.Availabilities.Operative,
                                        EveryEVSE:          isAll,
                                        By:                 "a ChangeAvailability over OCPP 1.6",
                                        CancellationToken:  cancellationToken
                                    );

                return new OCPPv1_6.CP.ChangeAvailabilityResponse(
                           request,
                           answer.Result switch {
                               AvailabilityResult.Accepted   => OCPPv1_6.AvailabilityStatus.Accepted,
                               AvailabilityResult.Scheduled  => OCPPv1_6.AvailabilityStatus.Scheduled,
                               _                             => OCPPv1_6.AvailabilityStatus.Rejected
                           }
                       );

            };

            ChargingStation.OnChangeAvailabilityByOwner = async (request, cancellationToken) => {

                var answer  = await ChangeAvailability(
                                        EVSEId:             request.EVSE?.Id.Value,
                                        ConnectorId:        request.EVSE?.ConnectorId?.Value,
                                        Operative:          request.OperationalStatus == OCPPv2_1.OperationalStatus.Operative,
                                        EveryEVSE:          false,
                                        By:                 "a ChangeAvailability over OCPP 2.1",
                                        CancellationToken:  cancellationToken
                                    );

                return new OCPPv2_1.CS.ChangeAvailabilityResponse(
                           request,
                           answer.Result switch {
                               AvailabilityResult.Accepted   => OCPPv2_1.ChangeAvailabilityStatus.Accepted,
                               AvailabilityResult.Scheduled  => OCPPv2_1.ChangeAvailabilityStatus.Scheduled,
                               _                             => OCPPv2_1.ChangeAvailabilityStatus.Rejected
                           },
                           answer.ReasonCode is null
                               ? null
                               : new OCPPv2_1.StatusInfo(answer.ReasonCode, answer.Why)
                       );

            };

        }

        #endregion

        #region ChangeAvailability(EVSEId, ConnectorId, Operative, EveryEVSE, By, CancellationToken)

        /// <summary>
        /// Take this station or one of its EVSEs out of service, or into it.
        /// </summary>
        /// <remarks>
        /// A connector is switched where it is the only one of its EVSE: the two
        /// are one there. Of several, none is out of service by itself, as this
        /// station does not know which of them somebody charges through.
        /// </remarks>
        /// <param name="EVSEId">The EVSE, or null for the station.</param>
        /// <param name="ConnectorId">One of its connectors, or null for the EVSE.</param>
        /// <param name="Operative">Whether it is to be in service, or out of it.</param>
        /// <param name="EveryEVSE">With the station, whether the switches of all of its EVSEs are turned along.</param>
        /// <param name="By">Who asked for it, for the log: "a ChangeAvailability over OCPP 2.1".</param>
        /// <param name="CancellationToken">Ends the waiting for somebody else who is changing this station.</param>
        public async Task<AvailabilityAnswer> ChangeAvailability(UInt64?            EVSEId,
                                                                 UInt64?            ConnectorId,
                                                                 Boolean            Operative,
                                                                 Boolean            EveryEVSE,
                                                                 String             By,
                                                                 CancellationToken  CancellationToken   = default)
        {

            var answer = await reconfigureLock.WaitAsync(WaitForOtherChanges, CancellationToken)
                             ? null
                             : new AvailabilityAnswer(
                                   AvailabilityResult.Rejected,
                                   "InternalError",
                                   "The configuration of this charging station is being changed; ask again."
                               );

            if (answer is null)
            {
                try
                {
                    answer = ChangeAvailabilityWithin(EVSEId, ConnectorId, Operative, EveryEVSE, By);
                }
                finally
                {
                    reconfigureLock.Release();
                }
            }

            if (answer.Result == AvailabilityResult.Rejected)
                Log.Notice($"{Capitalized(By)} asked to take {(EVSEId.HasValue ? $"EVSE {EVSEId}" : "this charging station")} {(Operative ? "into" : "out of")} service, and was rejected: {answer.Why}", "evses", "ocpp");

            return answer;

        }

        #endregion

        #region (private) ChangeAvailabilityWithin(EVSEId, ConnectorId, Operative, EveryEVSE, By)

        /// <summary>
        /// The same, for whoever holds the lock of the configuration.
        /// </summary>
        private AvailabilityAnswer ChangeAvailabilityWithin(UInt64?  EVSEId,
                                                            UInt64?  ConnectorId,
                                                            Boolean  Operative,
                                                            Boolean  EveryEVSE,
                                                            String   By)
        {

            if (EVSEId.HasValue)
            {

                var asked = EVSEs.FirstOrDefault(evse => evse.Id == EVSEId.Value);

                if (asked is null)
                    return new AvailabilityAnswer(AvailabilityResult.Rejected,
                                                  "UnknownEvse",
                                                  $"This charging station has no EVSE {EVSEId}.");

                if (ConnectorId.HasValue)
                {

                    if (ConnectorId.Value == 0 || ConnectorId.Value > (UInt64) asked.Connectors.Count)
                        return new AvailabilityAnswer(AvailabilityResult.Rejected,
                                                      "UnknownConnectorId",
                                                      $"EVSE {EVSEId} has no connector {ConnectorId}.");

                    if (asked.Connectors.Count > 1 && asked.Operative != Operative)
                        return new AvailabilityAnswer(AvailabilityResult.Rejected,
                                                      "UnsupportedRequest",
                                                      $"EVSE {EVSEId} has {asked.Connectors.Count} connectors, which are in service and out of it together: ask for the EVSE.");

                }

            }

            var station  = EVSEId.HasValue
                               ? IsOperative
                               : Operative;

            var evses    = EVSEs.Select(evse => (EveryEVSE || evse.Id == EVSEId) && evse.Operative != Operative
                                                    ? evse with { Operative = Operative }
                                                    : evse).
                                 ToArray();

            if (!TryTurnTheSwitches(station, evses, By, out var error))
                return new AvailabilityAnswer(AvailabilityResult.Rejected, "InternalError", error);

            // Asked after the switches were turned: whoever started meanwhile
            // charges to the end as well. Asked again before that end, the
            // answer is the same.
            return new AvailabilityAnswer(
                       !Operative && evses.Any(evse => (!EVSEId.HasValue || evse.Id == EVSEId) && sessions.ContainsKey(evse.Id))
                           ? AvailabilityResult.Scheduled
                           : AvailabilityResult.Accepted
                   );

        }

        #endregion

        #region (private) TryTurnTheSwitches(Station, EVSEs, By, out Error)

        /// <summary>
        /// Write down what is in service and put it into effect, at the OCPP
        /// nodes there are - for whoever holds the lock of the configuration.
        /// </summary>
        /// <param name="Station">Whether this station is in service as a whole.</param>
        /// <param name="EVSEs">Its EVSEs, which differ from those it has in their switches alone.</param>
        /// <param name="By">Who asked for it, for the log.</param>
        /// <param name="Error">Why it could not be written down; nothing changed then.</param>
        private Boolean TryTurnTheSwitches(Boolean                           Station,
                                           IReadOnlyList<EVSEConfig>         EVSEs,
                                           String                            By,
                                           [NotNullWhen(false)] out String?  Error)
        {

            Error = null;

            var stationTurned  = Station != IsOperative;
            var evsesTurned    = !EVSEConfig.SameAvailability(EVSEs, this.EVSEs);

            if (!stationTurned && !evsesTurned)
                return true;

            // Both at once, so that the file never says half of it.
            if (!ConfigFile.TryLoadDocument(out var document, out Error))
                return false;

            if (stationTurned)
                document[AvailabilityConfiguration.SectionName]   = new AvailabilityConfiguration(Station).ToJSON();

            if (evsesTurned)
                document[StationConfiguration.EVSEsSectionName]   = new JArray(EVSEs.Select(evse => evse.ToJSON()));

            if (!ConfigFile.TryWrite(document, out Error))
                return false;

            var before   = this.EVSEs.ToDictionary(evse => evse.Id, evse => evse.Operative);

            IsOperative  = Station;
            this.EVSEs   = EVSEs;

            TellWhatIsInService(cs01, cs02, EVSEs);
            LetGoOfWhatIsHeldOutOfService();

            if (stationTurned)
                Log.Notice(
                    $"This charging station was taken {(Station ? "into" : "out of")} service as a whole by {By}." +
                    (Station && EVSEs.Any(evse => !evse.Operative)
                         ? $" Out of service by itself is still EVSE {String.Join(", ", EVSEs.Where(evse => !evse.Operative).Select(evse => evse.Id))}."
                         : ""),
                    "evses", "config"
                );

            foreach (var evse in EVSEs.Where(evse => before.GetValueOrDefault(evse.Id) != evse.Operative))
                Log.Notice(
                    $"EVSE {evse.Id} was taken {(evse.Operative ? "into" : "out of")} service by {By}." +
                    (evse.Operative && !Station
                         ? " This charging station as a whole is out of service still."
                         : ""),
                    "evses", "config"
                );

            foreach (var evse in EVSEs.Where(evse => !IsInService(evse) && sessions.ContainsKey(evse.Id)))
                Log.Notice(
                    $"EVSE {evse.Id} goes out of service when the session on it ends. " +
                    "Taking an EVSE out of service does not stop a car that is already charging.",
                    "evses"
                );

            return true;

        }

        #endregion

        #region (private) TellWhatIsInService(ChargePoint, ChargingStation, EVSEs)

        /// <summary>
        /// Tell the OCPP nodes what is in service: they answer a ReserveNow, and
        /// say it in their Device Model.
        /// </summary>
        /// <remarks>
        /// OCPP 2.1 has a switch for the station and one for each EVSE. OCPP 1.6
        /// knows only what its connectors are, and those are the cables, in the
        /// order the node was built with - see BuildOCPPNodes.
        /// </remarks>
        private void TellWhatIsInService(OCPPv1_6.TestChargePointNode         ChargePoint,
                                         OCPPv2_1.CS.TestChargingStationNode  ChargingStation,
                                         IReadOnlyList<EVSEConfig>            EVSEs)
        {

            ChargingStation.AdminStatus = IsOperative
                                              ? OCPPv2_1.OperationalStatus.Operative
                                              : OCPPv2_1.OperationalStatus.Inoperative;

            foreach (var evse in EVSEs)
                if (ChargingStation.TryGetEVSE(OCPPv2_1.EVSE_Id.Parse(evse.Id), out var known))
                    known.AdminStatus = evse.Operative
                                            ? OCPPv2_1.OperationalStatus.Operative
                                            : OCPPv2_1.OperationalStatus.Inoperative;


            ChargePoint.Availability = IsOperative
                                           ? OCPPv1_6.Availabilities.Operative
                                           : OCPPv1_6.Availabilities.Inoperative;

            foreach (var (connector, evse) in ChargePoint.Connectors.OrderBy(connector => connector.Id).
                                                          Zip(EVSEs.SelectMany(evse => evse.Connectors.Select(_ => evse))))
            {
                connector.Availability = IsInService(evse)
                                             ? OCPPv1_6.Availabilities.Operative
                                             : OCPPv1_6.Availabilities.Inoperative;
            }

        }

        #endregion

        #region (private) LetGoOfWhatIsHeldOutOfService()

        /// <summary>
        /// Let go of every reservation this station can no longer keep: one of
        /// an EVSE that is out of service, and one of any EVSE where none is
        /// left.
        /// </summary>
        private void LetGoOfWhatIsHeldOutOfService()
        {

            foreach (var reservation in cs02.Reservations.ToArray())
            {

                if (EVSEs.Any(evse => IsInService(evse) &&
                                      (!reservation.EVSEId.HasValue || evse.Id == reservation.EVSEId.Value.Value)))
                {
                    continue;
                }

                cs02.CancelReservation(reservation.Id);

                Log.Notice(
                    reservation.EVSEId.HasValue
                        ? $"The reservation {reservation.Id} at EVSE {reservation.EVSEId.Value.Value} was let go: that EVSE was taken out of service."
                        : $"The reservation {reservation.Id} was let go: every EVSE of this charging station is out of service.",
                    "reservation"
                );

            }

        }

        #endregion

    }

}
