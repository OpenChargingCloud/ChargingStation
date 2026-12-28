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

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// What a back end may ask of a charging station over OCPP, and this one
    /// does not do: refused, with the reason.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The OCPP nodes this station is built on answer more than it can do: they
    /// are the ones the tests of the protocol talk to, and say "Accepted" to a
    /// charging profile, a local list or a cable plugged in by remote control.
    /// Said by a charging station, that is a promise: a back end that was told
    /// "Accepted" to a limit relies on the limit, and one that took an EVSE out
    /// of service sends somebody with a screwdriver. So what nothing here follows
    /// is answered NotSupported, the CALLERROR OCPP has for it - for smart
    /// charging the specification asks for that word (use case K01).
    /// </para>
    /// <para>
    /// Asked for after the rights: whoever may not ask is told that, and not what
    /// this station can do. What is implemented one day is taken from the list.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region (static) NotSupported21 / NotSupported16

        private const String NoSmartCharging      = "This charging station has no smart charging: it follows no charging profile, and calculates no schedule.";
        private const String NoBidirectional      = "This charging station does not feed energy back.";
        private const String NoLocalList          = "This charging station keeps no local authorization list.";
        private const String NoCustomerData       = "This charging station does not look for the data of a customer, and removes none.";
        private const String NoPublishedFirmware  = "This charging station publishes no firmware for others.";
        private const String NoRevocationLists    = "This charging station fetches no certificate revocation list.";
        private const String NoRunningCost        = "This charging station shows no running cost a back end calculated.";
        private const String NoFiles              = "This charging station keeps no files for a back end; its log is asked for with GetLog.";
        private const String NoE2ETariffs         = "This charging station takes its tariffs with SetDefaultTariff, and no end-to-end signed ones.";
        private const String NoSimulator          = "This charging station is no simulator: nobody plugs in a cable, swipes a card or moves its clock over OCPP.";

        /// <summary>
        /// What this station does not do of what may be asked over OCPP 2.1, and
        /// why, by its action.
        /// </summary>
        public static readonly IReadOnlyDictionary<String, String> NotSupported21 = new Dictionary<String, String>(StringComparer.Ordinal) {

            { "SetChargingProfile",            NoSmartCharging     },
            { "GetCompositeSchedule",          NoSmartCharging     },
            { "UpdateDynamicSchedule",         NoSmartCharging     },
            { "UsePriorityCharging",           NoSmartCharging     },

            { "NotifyAllowedEnergyTransfer",   NoBidirectional     },
            { "AFRRSignal",                    NoBidirectional     },

            { "SendLocalList",                 NoLocalList         },
            { "CustomerInformation",           NoCustomerData      },
            { "PublishFirmware",               NoPublishedFirmware },
            { "UnpublishFirmware",             NoPublishedFirmware },
            { "NotifyCRL",                     NoRevocationLists   },
            { "CostUpdated",                   NoRunningCost       },

            // Vendor extensions of the nodes.
            { "GetFile",                       NoFiles             },
            { "SendFile",                      NoFiles             },
            { "DeleteFile",                    NoFiles             },
            { "ListDirectory",                 NoFiles             },

            { "SetDefaultE2EChargingTariff",   NoE2ETariffs        },
            { "GetDefaultChargingTariff",      NoE2ETariffs        },
            { "RemoveDefaultChargingTariff",   NoE2ETariffs        },

            { "AdjustTimeScale",               NoSimulator         },
            { "AttachCable",                   NoSimulator         },
            { "GetExecutingEnvironment",       NoSimulator         },
            { "GetPWMValue",                   NoSimulator         },
            { "SetCPVoltage",                  NoSimulator         },
            { "SetErrorState",                 NoSimulator         },
            { "SwipeRFIDCard",                 NoSimulator         },
            { "TimeTravel",                    NoSimulator         }

        };

        /// <summary>
        /// The same of OCPP 1.6. Its node answers what it does not know of smart
        /// charging and of the local list with a refusal of its own.
        /// </summary>
        public static readonly IReadOnlyDictionary<String, String> NotSupported16 = new Dictionary<String, String>(StringComparer.Ordinal) {
            { "AdjustTimeScale",               NoSimulator         },
            { "AttachCable",                   NoSimulator         },
            { "GetExecutingEnvironment",       NoSimulator         },
            { "GetPWMValue",                   NoSimulator         },
            { "SetCPVoltage",                  NoSimulator         },
            { "SetErrorState",                 NoSimulator         },
            { "SwipeRFIDCard",                 NoSimulator         },
            { "TimeTravel",                    NoSimulator         }
        };

        #endregion

        #region (private) AttachWhatIsNotSupported(ChargePoint, ChargingStation)

        /// <summary>
        /// Refuse, at both new OCPP nodes, what this station does not do, and
        /// answer what a node can only guess at: whether an EVSE is in service,
        /// and what became of a transaction.
        /// </summary>
        private void AttachWhatIsNotSupported(OCPPv1_6.TestChargePointNode         ChargePoint,
                                              OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {

            ChargePoint.    OCPP.IN.NotSupportedHere = (connection, action, payload) => NotSupported16.GetValueOrDefault(action);
            ChargingStation.OCPP.IN.NotSupportedHere = (connection, action, payload) => NotSupported21.GetValueOrDefault(action);

            // The connector of OCPP 1.6 is the EVSE, and 0 all of them.
            ChargePoint.OnChangeAvailabilityByOwner = (request, cancellationToken) =>

                Task.FromResult<OCPPv1_6.CP.ChangeAvailabilityResponse?>(
                    new OCPPv1_6.CP.ChangeAvailabilityResponse(
                        request,
                        IsAlready(request.ConnectorId.Value == 0 ? null : request.ConnectorId.Value,
                                  null,
                                  request.Availability == OCPPv1_6.Availabilities.Operative,
                                  "1.6",
                                  out _)
                            ? OCPPv1_6.AvailabilityStatus.Accepted
                            : OCPPv1_6.AvailabilityStatus.Rejected
                    )
                );

            ChargingStation.OnChangeAvailabilityByOwner = (request, cancellationToken) => {

                var isAlready = IsAlready(request.EVSE?.Id.Value,
                                          request.EVSE?.ConnectorId?.Value,
                                          request.OperationalStatus == OCPPv2_1.OperationalStatus.Operative,
                                          "2.1",
                                          out var why);

                return Task.FromResult<OCPPv2_1.CS.ChangeAvailabilityResponse?>(
                           new OCPPv2_1.CS.ChangeAvailabilityResponse(
                               request,
                               isAlready
                                   ? OCPPv2_1.ChangeAvailabilityStatus.Accepted
                                   : OCPPv2_1.ChangeAvailabilityStatus.Rejected,
                               isAlready
                                   ? null
                                   : new OCPPv2_1.StatusInfo("UnsupportedRequest", why)
                           )
                       );

            };

            ChargingStation.OnGetTransactionStatusByOwner = (request, cancellationToken) => {

                var id = request.TransactionId?.ToString();

                return Task.FromResult<OCPPv2_1.CS.GetTransactionStatusResponse?>(
                           new OCPPv2_1.CS.GetTransactionStatusResponse(
                               request,
                               MessagesInQueue:   ocppQueue21.Pending.Any(message => message.Kind == TransactionEventKind &&
                                                                                     (id is null || message.Payload["transaction"]?.ToString() == id)),
                               OngoingIndicator:  id is null
                                                      ? null
                                                      : Transactions.Of(id)?.IsRunning ?? false
                           )
                       );

            };

        }

        #endregion

        #region (private) IsAlready(EVSEId, ConnectorId, Operative, Version, out Why)

        /// <summary>
        /// Whether what a ChangeAvailability asks for is so already: then it is
        /// accepted, as OCPP says (G03.FR.03). Otherwise it is rejected: an EVSE
        /// goes out of service on the page of the EVSEs, and no back end does it.
        /// </summary>
        /// <remarks>
        /// Not done over OCPP yet: a change of the EVSEs builds the OCPP nodes
        /// anew and hangs up every connection, the one the request came over
        /// among them, and OCPP keeps what a station, an EVSE and a connector
        /// were set to apart, where this station has one switch per EVSE.
        /// </remarks>
        /// <param name="EVSEId">The EVSE, or null for all of them.</param>
        /// <param name="ConnectorId">One of its connectors, or null for all of them.</param>
        /// <param name="Operative">Whether it is to be in service, or out of it.</param>
        /// <param name="Version">Of OCPP, for the log.</param>
        /// <param name="Why">Why it is rejected, where it is.</param>
        private Boolean IsAlready(UInt64?      EVSEId,
                                  UInt64?      ConnectorId,
                                  Boolean      Operative,
                                  String       Version,
                                  out String?  Why)
        {

            var asked = EVSEId.HasValue
                            ? EVSEs.Where(evse => evse.Id == EVSEId.Value).ToArray()
                            : [.. EVSEs];

            Why = asked.Length == 0

                      ? EVSEId.HasValue
                            ? $"This charging station has no EVSE {EVSEId}."
                            : "This charging station has no EVSE."

                      : ConnectorId.HasValue && (ConnectorId.Value == 0 || ConnectorId.Value > (UInt64) asked[0].Connectors.Count)

                            ? $"EVSE {EVSEId} has no connector {ConnectorId}."

                            : asked.All(evse => evse.Operative == Operative)
                                  ? null
                                  : "An EVSE of this charging station is taken out of service, and into it, on its own page of the EVSEs, and not over OCPP.";

            if (Why is not null)
                Log.Notice($"A ChangeAvailability over OCPP {Version} asked to take {(EVSEId.HasValue ? $"EVSE {EVSEId}" : "this charging station")} {(Operative ? "into" : "out of")} service, and was rejected: {Why}", "evses", "ocpp");

            return Why is null;

        }

        #endregion

    }

}
