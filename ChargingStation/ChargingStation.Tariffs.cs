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

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The price of charging here, as the display shows it: the default tariff
    /// a CSMS gives each EVSE with SetDefaultTariff - of OCPP 2.1, or the same
    /// as a message of its own of OCPP 1.6, by connector id - the ad hoc
    /// tariff of its payment page (phase 4 of docs/WebPayment-Concept.md in
    /// CSMSCLI). The display and the phone then show the same price.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Kept, not counted.</b> This station counts no costs: it keeps the
    /// tariff to show what it costs, and the CSMS counts. A tariff for EVSE 0
    /// is the tariff of every EVSE, and takes the place of those given to
    /// single EVSEs; one given to an EVSE comes before that of EVSE 0. Kept
    /// while the station runs - a CSMS gives its tariffs again once a
    /// station registered.
    /// </para>
    /// <para>
    /// <b>Gross.</b> The prices of OCPP 2.1 are without taxes, and the tax
    /// rates of a dimension go beside them. What somebody standing in front
    /// of the station pays is the price with them: the price times one and
    /// the rates, to <see cref="GrossDecimals"/> places. A dimension without
    /// tax rates has none to add.
    /// </para>
    /// <para>
    /// <b>Now, at the start.</b> Of the prices of a dimension, the display
    /// shows the first whose conditions hold now, in the station's local time,
    /// and for a charge that starts now - no energy, no time yet. Whether
    /// another may come to apply during the charge - a price of more energy,
    /// of a longer time, of more power - is said beside it: "conditional".
    /// </para>
    /// <para>
    /// <b>Taken away.</b> A ClearTariffs of the CSMS takes the tariffs it
    /// names away - all of them where it names none, those given to one EVSE
    /// where it names that EVSE - and the display no longer shows their
    /// price. A GetTariffs says which tariffs are kept, and at which EVSEs
    /// each is in force.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// The places a gross price is given to: what the payment page shows,
        /// a price of 0.4899 per kWh is not 0.49.
        /// </summary>
        public const Int32 GrossDecimals = 4;

        /// <summary>
        /// The default tariff of each EVSE, by its id: 0 for all of them.
        /// </summary>
        private readonly ConcurrentDictionary<UInt16, OCPPv2_1.Tariff>  defaultTariffs      = new();
        private readonly Lock                                            defaultTariffsLock  = new();

        #endregion


        #region DefaultTariffOf(EVSEId)

        /// <summary>
        /// The default tariff of an EVSE: the one it was given, or else the one
        /// of all EVSEs, or null.
        /// </summary>
        /// <param name="EVSEId">The EVSE.</param>
        public OCPPv2_1.Tariff? DefaultTariffOf(Byte EVSEId)

            => defaultTariffs.TryGetValue(EVSEId, out var given)
                   ? given
                   : defaultTariffs.TryGetValue(0, out var ofAll)
                         ? ofAll
                         : null;

        #endregion

        #region SetDefaultTariff(Request)

        /// <summary>
        /// A CSMS gives an EVSE - or, as EVSE 0, every EVSE - its default
        /// tariff: kept, where this station has that EVSE, and where no other
        /// tariff of the same id is kept already.
        /// </summary>
        /// <param name="Request">The SetDefaultTariff of the CSMS.</param>
        public OCPPv2_1.CS.SetDefaultTariffResponse SetDefaultTariff(OCPPv2_1.CSMS.SetDefaultTariffRequest Request)
        {

            var (status, reason, words) = SetDefaultTariffOf(Request.EVSEId.Value, Request.Tariff);

            return new OCPPv2_1.CS.SetDefaultTariffResponse(
                       Request,
                       status,
                       reason is null ? null : new OCPPv2_1.StatusInfo(reason, words)
                   );

        }

        #endregion

        #region SetDefaultTariff16(Request)

        /// <summary>
        /// A CSMS of OCPP 1.6 gives an EVSE - by its connector id, 0 for every
        /// EVSE - its default tariff, as OCPP 1.6 has it here: a message of its
        /// own, the same tariff as in OCPP 2.1 - taken as one of OCPP 2.1. The
        /// display then shows its price, and a session begins with its text.
        /// </summary>
        /// <param name="Request">The SetDefaultTariff of OCPP 1.6 of the CSMS.</param>
        public OCPPv1_6.CP.SetDefaultTariffResponse SetDefaultTariff16(OCPPv1_6.CS.SetDefaultTariffRequest Request)
        {

            if (!OCPPv2_1.Tariff.TryParse(Request.Tariff.ToJSON(), out var tariff, out var problem))
                return new OCPPv1_6.CP.SetDefaultTariffResponse(
                           Request,
                           OCPPv1_6.TariffSetStatus.Rejected,
                           new OCPPv1_6.NetworkTimeStatusInfo("InvalidTariff", $"The tariff '{Request.Tariff.Id}' cannot be read: {problem}")
                       );

            var (status, reason, words) = SetDefaultTariffOf(Request.ConnectorId.Value, tariff);

            return new OCPPv1_6.CP.SetDefaultTariffResponse(
                       Request,
                       OCPPv1_6.TariffSetStatus.Parse(status.ToString()),
                       reason is null ? null : new OCPPv1_6.NetworkTimeStatusInfo(reason, words)
                   );

        }

        #endregion

        #region (private) SetDefaultTariffOf(EVSEId, Tariff)

        /// <summary>
        /// The default tariff of an EVSE, or of every EVSE as EVSE 0, of
        /// whichever version of OCPP: its status, and the reason code and words
        /// of a refusal.
        /// </summary>
        private (OCPPv2_1.TariffSetStatus Status, String? Reason, String? Words) SetDefaultTariffOf(UInt64           EVSEId,
                                                                                                    OCPPv2_1.Tariff  Tariff)
        {

            if (EVSEId > Byte.MaxValue || EVSEId != 0 && !EVSEs.Any(evse => evse.Id == EVSEId))
            {
                Log.Notice($"The CSMS gave EVSE {EVSEId}, which this station does not have, the tariff '{Tariff.Id}': refused.", "tariffs", "ocpp");
                return (OCPPv2_1.TariffSetStatus.Rejected, "UnknownEvse", $"This station has no EVSE {EVSEId}.");
            }

            var evseId = (Byte) EVSEId;

            lock (defaultTariffsLock)
            {

                // An id is one tariff: another one under it is a mistake of
                // the CSMS, not a change of price (OCPP 2.1, DuplicateTariffId).
                // The same one again is taken as it is.
                var json = Tariff.ToJSON().ToString(Newtonsoft.Json.Formatting.None);

                if (defaultTariffs.Values.Any(kept => kept.Id == Tariff.Id && kept.ToJSON().ToString(Newtonsoft.Json.Formatting.None) != json))
                {
                    Log.Notice($"The CSMS gave EVSE {evseId} a tariff '{Tariff.Id}' other than the one of that id this station keeps: refused.", "tariffs", "ocpp");
                    return (OCPPv2_1.TariffSetStatus.DuplicateTariffId, "DuplicateTariffId", $"Another tariff '{Tariff.Id}' is kept here.");
                }

                // The tariff of every EVSE takes the place of those given to
                // single ones.
                if (evseId == 0)
                    defaultTariffs.Clear();

                defaultTariffs[evseId] = Tariff;

            }

            Log.Info(evseId == 0
                         ? $"The CSMS gave every EVSE the tariff '{Tariff.Id}': the display shows its price."
                         : $"The CSMS gave EVSE {evseId} the tariff '{Tariff.Id}': the display shows its price.",
                     "tariffs", "ocpp", "kiosk");

            return (OCPPv2_1.TariffSetStatus.Accepted, null, null);

        }

        #endregion

        #region ClearTariffs(Request)

        /// <summary>
        /// A CSMS takes tariffs away: those it names, or all of them - of one
        /// EVSE, where it names one (EVSE 0: the tariff of every EVSE), or of
        /// all. A tariff it names that is not kept there is answered with
        /// NoTariff, and so is a ClearTariffs that finds none at all.
        /// </summary>
        /// <param name="Request">The ClearTariffs of the CSMS.</param>
        public OCPPv2_1.CS.ClearTariffsResponse ClearTariffs(OCPPv2_1.CSMS.ClearTariffsRequest Request)
        {

            if (Request.EVSEId is OCPPv2_1.EVSE_Id evse && evse.Value != 0 && !EVSEs.Any(known => known.Id == evse.Value))
            {

                Log.Notice($"The CSMS took the tariffs of EVSE {evse.Value} away, which this station does not have: refused.", "tariffs", "ocpp");

                return new OCPPv2_1.CS.ClearTariffsResponse(
                           Request,
                           [ new OCPPv2_1.ClearTariffsResult(
                                 OCPPv2_1.TariffClearStatus.Rejected,
                                 StatusInfo: new OCPPv2_1.StatusInfo("UnknownEvse", $"This station has no EVSE {evse.Value}.")
                             ) ]
                       );

            }

            var named   = Request.TariffIds.Distinct().ToArray();
            var gone    = new List<OCPPv2_1.Tariff_Id>();

            lock (defaultTariffsLock)
            {

                foreach (var (evseId, tariff) in defaultTariffs.ToArray())
                {

                    if (Request.EVSEId is OCPPv2_1.EVSE_Id only && only.Value != evseId)
                        continue;

                    if (named.Length > 0 && !named.Contains(tariff.Id))
                        continue;

                    defaultTariffs.TryRemove(evseId, out _);

                    if (!gone.Contains(tariff.Id))
                        gone.Add(tariff.Id);

                }

            }

            var where = Request.EVSEId is OCPPv2_1.EVSE_Id at
                            ? at.Value == 0 ? " of every EVSE" : $" of EVSE {at.Value}"
                            : "";

            if (gone.Count > 0)
                Log.Info($"The CSMS took the tariff{(gone.Count == 1 ? "" : "s")}{where} {String.Join(", ", gone.Select(id => $"'{id}'"))} away: the display no longer shows {(gone.Count == 1 ? "its" : "their")} price.",
                         "tariffs", "ocpp", "kiosk");

            var results = named.Length > 0
                              ? named.Select(id => new OCPPv2_1.ClearTariffsResult(
                                                       gone.Contains(id)
                                                           ? OCPPv2_1.TariffClearStatus.Accepted
                                                           : OCPPv2_1.TariffClearStatus.NoTariff,
                                                       id
                                                   )).ToArray()
                              : gone.Count > 0
                                    ? gone.Select(id => new OCPPv2_1.ClearTariffsResult(OCPPv2_1.TariffClearStatus.Accepted, id)).ToArray()
                                    : [ new OCPPv2_1.ClearTariffsResult(OCPPv2_1.TariffClearStatus.NoTariff) ];

            return new OCPPv2_1.CS.ClearTariffsResponse(
                       Request,
                       results
                   );

        }

        #endregion

        #region GetTariffs(Request)

        /// <summary>
        /// Which tariffs this station keeps - those in force at one EVSE, where
        /// the CSMS names one other than 0 - and at which of its EVSEs each is
        /// in force. A tariff of every EVSE that each of them has one of its own
        /// in place of is kept still, at none.
        /// </summary>
        /// <param name="Request">The GetTariffs of the CSMS.</param>
        public OCPPv2_1.CS.GetTariffsResponse GetTariffs(OCPPv2_1.CSMS.GetTariffsRequest Request)
        {

            var asked = Request.EVSEId is OCPPv2_1.EVSE_Id evse && evse.Value != 0
                            ? (Byte?) evse.Value
                            : null;

            if (asked is Byte unknown && !EVSEs.Any(known => known.Id == unknown))
                return new OCPPv2_1.CS.GetTariffsResponse(
                           Request,
                           OCPPv2_1.TariffGetStatus.Rejected,
                           [],
                           new OCPPv2_1.StatusInfo("UnknownEvse", $"This station has no EVSE {unknown}.")
                       );

            var assignments = new List<OCPPv2_1.TariffAssignment>();

            foreach (var tariff in defaultTariffs.Values.DistinctBy(tariff => tariff.Id).OrderBy(tariff => tariff.Id.ToString()))
            {

                var inForceAt = EVSEs.Where (evse => DefaultTariffOf(evse.Id)?.Id == tariff.Id).
                                      Select(evse => OCPPv2_1.EVSE_Id.Parse(evse.Id)).
                                      ToArray();

                if (asked is Byte only && !inForceAt.Any(evse => evse.Value == only))
                    continue;

                assignments.Add(new OCPPv2_1.TariffAssignment(
                                    tariff.Id,
                                    OCPPv2_1.TariffKind.DefaultTariff,
                                    inForceAt,
                                    ValidFrom: tariff.ValidFrom
                                ));

            }

            return new OCPPv2_1.CS.GetTariffsResponse(
                       Request,
                       assignments.Count > 0
                           ? OCPPv2_1.TariffGetStatus.Accepted
                           : OCPPv2_1.TariffGetStatus.NoTariff,
                       assignments
                   );

        }

        #endregion

        #region TariffJSON(EVSEId, Now)

        /// <summary>
        /// The price of charging at an EVSE as the display shows it, or null
        /// where it has no tariff that holds now.
        /// </summary>
        /// <param name="EVSEId">The EVSE.</param>
        /// <param name="Now">Now.</param>
        public JObject? TariffJSON(Byte            EVSEId,
                                   DateTimeOffset  Now)
        {

            if (DefaultTariffOf(EVSEId) is not OCPPv2_1.Tariff tariff)
                return null;

            if (tariff.ValidFrom is DateTimeOffset validFrom && Now < validFrom ||
                tariff.ValidTo   is DateTimeOffset validTo   && Now >= validTo)
                return null;

            var local       = InLocalTime(Now);

            var energy      = PriceJSON(tariff.Energy?.      Prices.Select(price => (price.PriceKWh,    price.Conditions)), tariff.Energy?.      TaxRates, local);
            var charging    = PriceJSON(tariff.ChargingTime?.Prices.Select(price => (price.PriceMinute, price.Conditions)), tariff.ChargingTime?.TaxRates, local);
            var idle        = PriceJSON(tariff.IdleTime?.    Prices.Select(price => (price.PriceMinute, price.Conditions)), tariff.IdleTime?.    TaxRates, local);
            var fixedFee    = PriceJSON(tariff.FixedFee?.    Prices.Select(price => (price.PriceFixed,  price.Conditions)), tariff.FixedFee?.    TaxRates, local);

            if (energy is null && charging is null && idle is null && fixedFee is null)
                return null;

            return new JObject(
                       new JProperty("id",            tariff.Id.ToString()),
                       new JProperty("currency",      tariff.Currency.ISOCode),
                       new JProperty("description",   DescriptionOf(tariff)),
                       new JProperty("energy",        energy),
                       new JProperty("chargingTime",  charging),
                       new JProperty("idleTime",      idle),
                       new JProperty("fixedFee",      fixedFee),
                       new JProperty("minCost",       CostJSON(tariff.MinCost)),
                       new JProperty("maxCost",       CostJSON(tariff.MaxCost))
                   );

        }

        #endregion


        #region (private) PriceJSON(Prices, TaxRates, Local)

        /// <summary>
        /// The price of a dimension the display shows: the first whose
        /// conditions hold now and at the start of a charge, with its taxes.
        /// </summary>
        private static JObject? PriceJSON(IEnumerable<(Decimal Price, OCPPv2_1.TariffConditions? Conditions)>?  Prices,
                                          IEnumerable<OCPPv2_1.TaxRate>?                                         TaxRates,
                                          DateTimeOffset                                                         Local)
        {

            if (Prices is null)
                return null;

            // The prices of today and of this hour.
            var now    = Prices.Where(price => HoldsAt(price.Conditions, Local)).ToArray();
            var first  = now.FirstOrDefault(price => HoldsAtTheStart(price.Conditions));

            if (first == default)
                return null;

            var rates  = (TaxRates ?? []).Select(rate => rate.Tax.Value).ToArray();
            var gross  = Math.Round(first.Price * (1 + rates.Sum() / 100m), GrossDecimals, MidpointRounding.AwayFromZero);

            return new JObject(
                       new JProperty("gross",        gross),
                       new JProperty("vat",          new JArray(rates)),
                       // Another price may come to apply during the charge - or
                       // this one may hang on what the charge is.
                       new JProperty("conditional",  now.Any(price => DependsOnTheCharge(price.Conditions)))
                   );

        }

        #endregion

        #region (private) CostJSON(Cost)

        /// <summary>
        /// The least or most a charge costs, gross: as the CSMS gave it with
        /// its taxes, or else without them, times one and its tax rates.
        /// </summary>
        private static Decimal? CostJSON(OCPPv2_1.Price? Cost)

            => Cost is OCPPv2_1.Price cost
                   ? cost.IncludingTaxes is Decimal gross
                         ? Math.Round(gross, GrossDecimals, MidpointRounding.AwayFromZero)
                         : cost.ExcludingTaxes is Decimal net
                               ? Math.Round(net * (1 + cost.TaxRates.Sum(rate => rate.Tax.Value) / 100m), GrossDecimals, MidpointRounding.AwayFromZero)
                               : null
                   : null;

        #endregion

        #region (private) HoldsAt(Conditions, Local)

        /// <summary>
        /// Whether the conditions of the day and of the hour hold at the given
        /// local time. A date to is the first day that no longer is, as in
        /// OCPI; an end of the day before its start goes over midnight.
        /// </summary>
        private static Boolean HoldsAt(OCPPv2_1.TariffConditions?  Conditions,
                                       DateTimeOffset               Local)
        {

            if (Conditions is null)
                return true;

            var date = DateOnly.FromDateTime(Local.DateTime);
            var time = TimeOnly.FromDateTime(Local.DateTime);

            if (Conditions.ValidFrom is DateOnly from && date <  from) return false;
            if (Conditions.ValidTo   is DateOnly to   && date >= to)   return false;

            if (Conditions.DaysOfWeek.Any() && !Conditions.DaysOfWeek.Contains(Local.DayOfWeek))
                return false;

            return (Conditions.StartTimeOfDay, Conditions.EndTimeOfDay) switch {
                       (TimeOnly start, TimeOnly end) when start <= end  => time >= start && time < end,
                       (TimeOnly start, TimeOnly end)                    => time >= start || time < end,
                       (TimeOnly start, null)                            => time >= start,
                       (null,           TimeOnly end)                    => time <  end,
                       _                                                 => true
                   };

        }

        #endregion

        #region (private) HoldsAtTheStart(Conditions)

        /// <summary>
        /// Whether a price applies to a charge that starts now: none that asks
        /// for some energy or time first.
        /// </summary>
        private static Boolean HoldsAtTheStart(OCPPv2_1.TariffConditions? Conditions)

            => Conditions is null ||
               (Conditions.MinEnergy       is null || Conditions.MinEnergy.Value.Value <= 0) &&
               (Conditions.MinTime         is null || Conditions.MinTime         <= TimeSpan.Zero) &&
               (Conditions.MinChargingTime is null || Conditions.MinChargingTime <= TimeSpan.Zero) &&
               (Conditions.MinIdleTime     is null || Conditions.MinIdleTime     <= TimeSpan.Zero);

        #endregion

        #region (private) DependsOnTheCharge(Conditions)

        /// <summary>
        /// Whether a price hangs on what the charge is: its energy, its time,
        /// its power or current, the car or the way it is paid.
        /// </summary>
        private static Boolean DependsOnTheCharge(OCPPv2_1.TariffConditions? Conditions)

            => Conditions is not null &&
               (Conditions.MinEnergy       is not null || Conditions.MaxEnergy       is not null ||
                Conditions.MinTime         is not null || Conditions.MaxTime         is not null ||
                Conditions.MinChargingTime is not null || Conditions.MaxChargingTime is not null ||
                Conditions.MinIdleTime     is not null || Conditions.MaxIdleTime     is not null ||
                Conditions.MinPower        is not null || Conditions.MaxPower        is not null ||
                Conditions.MinCurrent      is not null || Conditions.MaxCurrent      is not null ||
                Conditions.EVSEKind        is not null ||
                Conditions.PaymentBrand    is not null || Conditions.PaymentRecognition is not null);

        #endregion

        #region (private) DescriptionOf(Tariff)

        /// <summary>
        /// The description of a tariff in what the display speaks, or else
        /// the first, or null.
        /// </summary>
        private String? DescriptionOf(OCPPv2_1.Tariff Tariff)
        {

            var texts   = Tariff.Description.Where(text => !String.IsNullOrWhiteSpace(text.Content)).ToArray();
            var speaks  = Operator.PrimaryLanguage;

            return (speaks is not null
                        ? texts.FirstOrDefault(text => text.Language?.ToString().Split('-')[0].Equals(speaks, StringComparison.OrdinalIgnoreCase) == true)
                        : null)?.Content
                   ?? texts.FirstOrDefault()?.Content;

        }

        #endregion

    }

}
