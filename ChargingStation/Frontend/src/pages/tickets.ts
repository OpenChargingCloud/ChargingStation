import { api, type StationKeyAnswer, type StationKeyState, type TicketEMSP, type TicketLimits, type Tickets, type TicketsConfiguration } from '../api/client';
import { auth } from '../auth';
import { toURL } from '@node/basePath';
import { must } from '@node/html';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { errorMessage, field, formatTimestamp, numberField, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, type TemplateResult } from '@node/view';

/**
 * The charging tickets this station starts on by itself, when it does not
 * reach its CSMS or the phone does not reach the EMSP (white paper "Charging
 * Tickets", section 10): who the station is to a ticket - the operator's
 * party id and country, the id of each EVSE -, the ticket issuers and the
 * status list of every EMSP its CSMS gave them of, the clock floor and the
 * tickets it started on - and what the operator takes of each EMSP's
 * tickets at the most, changed here; and the station key its challenge to an
 * app is signed with, made anew and its certificate asked for here.
 *
 * The issuers and the status lists are the CSMS's to give, over OCPP 2.1:
 * this page only shows them. The party id and the country are the Operator
 * page's, the ids of the EVSEs the EVSEs page's.
 */
export const ticketsPage: Page = {

    title: 'Tickets',

    render({ root }) {

        const content = shell(root, {
            active:    '/configuration/tickets',
            title:     'Charging tickets',
            subtitle:  'What this station holds to start a charge on a ticket by itself, and what it takes of each EMSP at the most.',
            actions:   reloadButton(() => reload())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayChange = auth.can('tickets', 'edit');

        // Who the station is to a ticket is the operator's: linked to its page
        // for whoever may change it there.
        const mayChangeOperator = auth.can('operator', 'edit');

        let cancelled = false;
        let current:  Tickets | null              = null;
        let maxima:   TicketsConfiguration | null = null;


        function draw(): void {

            if (current === null)
                return;

            const tickets = current;

            render(content, html`

                ${mayChange ? nothing : html`
                    <div class="notice">${mayButNot('look at the charging tickets', 'change what is taken of them')}</div>
                `}

                <div class="cards">
                    ${identityCard(tickets)}
                    ${clockCard(tickets)}
                    ${limitsCard(tickets)}
                </div>

                <div class="cards">
                    ${stationKeyCard(tickets.stationKey)}
                </div>

                <div class="cards">
                    ${tickets.emsps.length === 0
                          ? html`<section class="card">
                                     <h2><i class="fa-solid fa-ticket"></i> No EMSP</h2>
                                     <p class="muted small">
                                         The CSMS gave this station no ticket issuers yet: it starts a charge on no ticket by itself.
                                     </p>
                                 </section>`
                          : tickets.emsps.map(emsp => emspCard(emsp))}
                </div>

            `);

        }


        /** Who the station is to a ticket, and whether that is enough to start on one. */
        function identityCard(Tickets: Tickets): TemplateResult {

            const identity = Tickets.identity;

            return html`
                <section class="card" id="ticket-identity">

                    <h2><i class="fa-solid fa-id-badge"></i> Who this station is to a ticket</h2>

                    <p class="hint">
                        ${identity.complete
                              ? html`<strong>Starts a charge on a ticket by itself.</strong>`
                              : html`<strong>Starts no charge on a ticket by itself:</strong> ${identity.why}`}
                    </p>

                    <div class="kv"><span class="k">Party ID</span><span class="v">${identity.partyId ?? '-'}</span></div>
                    <div class="kv"><span class="k">Country</span><span class="v">${identity.country ?? '-'}</span></div>

                    <div class="table-scroll">
                        <table class="records" id="ticket-evses">
                            <thead>
                                <tr><th>EVSE</th><th>EVSE ID</th><th>Power types</th></tr>
                            </thead>
                            <tbody>
                                ${identity.evses.map(evse => html`
                                    <tr>
                                        <td>${evse.id}</td>
                                        <td>${evse.evseId ?? '-'}</td>
                                        <td>${evse.powerTypes.length === 0 ? '-' : evse.powerTypes.join(', ')}</td>
                                    </tr>
                                `)}
                            </tbody>
                        </table>
                    </div>

                    <p class="hint">
                        The party ID ("DE*GEF") and the country ("DE") are the operator's,
                        ${mayChangeOperator
                              ? html`set on the <a href="${toURL('/configuration/operator')}" id="ticket-operator-link">Operator</a> page`
                              : html`<code>operator.partyId</code> and <code>operator.country</code> of the configuration file`};
                        the id of each EVSE is set on the
                        <a href="${toURL('/configuration/evses')}">EVSEs</a> page. A ticket names the EVSE it is
                        started at by that id; one without is not started on.
                    </p>

                </section>
            `;

        }

        /** The station's clock to a ticket, and the tickets it started on. */
        function clockCard(Tickets: Tickets): TemplateResult {

            return html`
                <section class="card" id="ticket-clock">

                    <h2><i class="fa-solid fa-clock"></i> Clock</h2>

                    <div class="kv"><span class="k">Now, to a ticket</span><span class="v">${formatTimestamp(Tickets.now)}</span></div>
                    <div class="kv"><span class="k">Clock floor</span><span class="v">${Tickets.clockFloor === null ? 'none' : formatTimestamp(Tickets.clockFloor)}</span></div>
                    <div class="kv"><span class="k">Started on</span><span class="v">${Tickets.startedOn} ticket(s) not over yet</span></div>

                    <p class="hint">
                        The clock floor is when the latest status list this station took was signed. It never goes
                        down, not even at a restart: the station never takes now as earlier, so that a clock that
                        went back makes no list young again. A ticket is started on once, and remembered until it is over.
                    </p>

                </section>
            `;

        }

        /** What the operator takes of each EMSP's tickets at the most: the form. */
        function limitsCard(Tickets: Tickets): TemplateResult {

            // "*" first, then the EMSPs in order, and one row more for another.
            const entries: [ string, TicketLimits ][] = [
                ...Object.entries(Tickets.limits).sort(([ a ], [ b ]) => a === '*' ? -1 : b === '*' ? 1 : a.localeCompare(b)),
                [ '', {} ]
            ];

            return html`
                <section class="card">

                    <h2><i class="fa-solid fa-sliders"></i> Limits</h2>

                    <form id="ticket-limits-form" class="form-stack" @submit=${(event: SubmitEvent) => saveLimits(event)}>

                        <div class="table-scroll">
                            <table class="records" id="ticket-limits">
                                <thead>
                                    <tr><th>EMSP</th><th>kW</th><th>Minutes</th><th>kWh</th></tr>
                                </thead>
                                <tbody>
                                    ${entries.map(([ emsp, limits ], row) => html`
                                        <tr data-row="${row}">
                                            <td><input type="text" name="emsp-${row}" maxlength="6" value="${emsp}"
                                                       placeholder="${row === entries.length - 1 ? 'DE*GDF or *' : ''}"
                                                       ?disabled=${!mayChange} /></td>
                                            <td><input type="number" name="kW-${row}" min="0" step="any" max="${maxima?.maxKW ?? ''}"
                                                       value="${limits.kW ?? ''}" ?disabled=${!mayChange} /></td>
                                            <td><input type="number" name="minutes-${row}" min="1" step="1" max="${maxima?.maxMinutes ?? ''}"
                                                       value="${limits.minutes ?? ''}" ?disabled=${!mayChange} /></td>
                                            <td><input type="number" name="kWh-${row}" min="0" step="any" max="${maxima?.maxKWh ?? ''}"
                                                       value="${limits.kWh ?? ''}" ?disabled=${!mayChange} /></td>
                                        </tr>
                                    `)}
                                </tbody>
                            </table>
                        </div>

                        <span class="hint">
                            What a charge on an EMSP's ticket takes at the most, where the station starts it by itself:
                            each limit of the ticket is narrowed to the one here, and one only the ticket has is kept.
                            By EMSP, as its party ("DE*GDF"); "*" for every EMSP without a row of its own. An empty field
                            limits nothing; an emptied EMSP takes its row away.
                        </span>

                        ${mayChange
                              ? html`
                                  <div class="form-actions">
                                      <button type="submit" class="btn primary">Save</button>
                                      <span class="form-notice" role="status"></span>
                                      <span class="form-error"  role="alert"></span>
                                  </div>
                                `
                              : nothing}

                    </form>

                </section>
            `;

        }

        /**
         * The station key: what the challenge to an app is signed with, whether
         * the CPO certified it, and - for whoever may - a new one, or its
         * certificate asked for.
         */
        function stationKeyCard(Key: StationKeyState): TemplateResult {

            return html`
                <section class="card" id="station-key">

                    <h2><i class="fa-solid fa-key"></i> Station key</h2>

                    ${Key.warning === null
                          ? nothing
                          : html`<p class="notice" id="station-key-warning">${Key.warning}</p>`}

                    ${Key.keyId === null
                          ? html`<p class="muted small">No station key was made yet.</p>`
                          : html`
                              <div class="kv"><span class="k">Key</span><span class="v"><code>${Key.keyId}</code>, ${Key.algorithm}</span></div>
                              <div class="kv"><span class="k">SHA-256 of its public key</span><span class="v"><code id="station-key-fingerprint">${Key.fingerprint}</code></span></div>
                              <div class="kv"><span class="k">Subject</span><span class="v">${Key.subject ?? '-'}</span></div>
                              <div class="kv"><span class="k">Certified</span><span class="v" id="station-key-certified">${Key.certified
                                                                                                              ? html`by ${Key.issuer} until ${formatTimestamp(Key.notAfter!)}`
                                                                                                              : 'no'}</span></div>
                              <details>
                                  <summary>Public key</summary>
                                  <pre class="small">${Key.publicKey}</pre>
                              </details>
                            `}

                    ${Key.askedAt === null
                          ? nothing
                          : html`<div class="kv"><span class="k">Certificate asked for</span><span class="v">${formatTimestamp(Key.askedAt)} over ${Key.askedOver}</span></div>`}

                    <p class="hint">
                        An app asks this station for a challenge before it hands over a charging ticket; the station
                        signs it with this key, and the app follows the key's certificate to the CPO's root. The
                        certificate is asked of the CSMS in SignCertificate, of the type ChargingTicketCertificate, as
                        soon as a CSMS accepted the station and again 30 days before it runs out. Without one the
                        challenge is still signed, with the SHA-256 of the public key as its key identifier.
                    </p>

                    ${mayChange
                          ? html`
                              <div class="form-actions" id="station-key-actions">
                                  <button type="button" class="btn" id="station-key-certify" @click=${() => stationKey('certify')}>Ask for its certificate</button>
                                  <button type="button" class="btn" id="station-key-new"     @click=${() => stationKey('new')}>Make a new key</button>
                                  <span class="form-notice" role="status"></span>
                                  <span class="form-error"  role="alert"></span>
                              </div>
                            `
                          : nothing}

                </section>
            `;

        }

        /** The ticket issuers and the status list of one EMSP. */
        function emspCard(EMSP: TicketEMSP): TemplateResult {

            const list = EMSP.statusList;

            return html`
                <section class="card ticket-emsp" data-emsp="${EMSP.emsp}">

                    <h2><i class="fa-solid fa-ticket"></i> ${EMSP.emsp}</h2>

                    ${EMSP.issuers.length === 0
                          ? html`<p class="hint">No ticket issuer: no ticket of ${EMSP.emsp} is believed.</p>`
                          : html`
                              <div class="table-scroll">
                                  <table class="records">
                                      <thead>
                                          <tr><th>Algorithm</th><th>Key ID</th><th>Until</th><th></th></tr>
                                      </thead>
                                      <tbody>
                                          ${EMSP.issuers.map(issuer => html`
                                              <tr>
                                                  <td>${issuer.algorithm}</td>
                                                  <td><code>${issuer.kid}</code></td>
                                                  <td>${formatTimestamp(issuer.notAfter)}</td>
                                                  <td>${issuer.valid ? 'believed' : 'over'}</td>
                                              </tr>
                                          `)}
                                      </tbody>
                                  </table>
                              </div>
                            `}

                    <p class="hint status-list">
                        ${list === null
                              ? html`No status list: no ticket of ${EMSP.emsp} is started on by the station itself.`
                              : html`Status list signed ${formatTimestamp(list.iat)}, believed until ${formatTimestamp(list.exp)}${list.over ? html` - <strong>over</strong>` : nothing};
                                     ${list.revoked} ticket(s) taken back.`}
                    </p>

                </section>
            `;

        }


        /**
         * The limits saved: all of them at once, a row without an EMSP left
         * out, an empty field limiting nothing - and drawn again as the station
         * took them.
         */
        async function saveLimits(event: SubmitEvent): Promise<void> {

            event.preventDefault();

            const form  = event.currentTarget as HTMLFormElement;
            const note  = must<HTMLElement>(form, '.form-notice');
            const error = must<HTMLElement>(form, '.form-error');

            note.textContent  = '';
            error.textContent = '';

            // Read before whileSaving switches the form off.
            const limits: Record<string, TicketLimits> = {};

            for (const row of form.querySelectorAll<HTMLElement>('tr[data-row]')) {

                const at    = row.dataset['row']!;
                const emsp  = field(form, `emsp-${at}`).toUpperCase();

                if (emsp === '')
                    continue;

                if (emsp in limits) {
                    error.textContent = `${emsp} has two rows.`;
                    return;
                }

                // NaN where nothing or no number was typed: no limit.
                const entry: TicketLimits = {};
                const kW       = numberField(form, `kW-${at}`);
                const minutes  = numberField(form, `minutes-${at}`);
                const kWh      = numberField(form, `kWh-${at}`);

                if (!Number.isNaN(kW))       entry.kW       = kW;
                if (!Number.isNaN(minutes))  entry.minutes  = minutes;
                if (!Number.isNaN(kWh))      entry.kWh      = kWh;

                limits[emsp] = entry;

            }

            try
            {

                maxima = await whileSaving(form, note, () => api.tickets.saveLimits(limits));

                if (cancelled || current === null)
                    return;

                current = { ...current, limits: maxima.limits };

                draw();
                form.reset();

                note.textContent = 'Saved.';

            }
            catch (problem)
            {
                if (!cancelled)
                    error.textContent = errorMessage(problem);
            }

        }


        /**
         * A new station key made, or its certificate asked for - and the key
         * drawn again as the station has it, with what it said.
         */
        async function stationKey(What: 'new' | 'certify'): Promise<void> {

            const card   = must<HTMLElement>(content, '#station-key');
            const note   = must<HTMLElement>(card, '.form-notice');
            const error  = must<HTMLElement>(card, '.form-error');

            note.textContent   = '';
            error.textContent  = '';

            try
            {

                const answer: StationKeyAnswer = await whileSaving(card, note, () => What === 'new'
                                                                                       ? api.tickets.newStationKey()
                                                                                       : api.tickets.certifyStationKey());

                if (cancelled || current === null)
                    return;

                const { said, ...key } = answer;

                current = { ...current, stationKey: key };

                draw();

                must<HTMLElement>(content, '#station-key .form-notice').textContent = said;

            }
            catch (problem)
            {
                if (!cancelled)
                    must<HTMLElement>(content, '#station-key .form-error').textContent = errorMessage(problem);
            }

        }


        async function load(): Promise<void> {

            try
            {

                const [ loaded, configured ] = await Promise.all([
                                                   api.tickets.get(),
                                                   api.tickets.limits().catch(() => null)
                                               ]);

                if (cancelled)
                    return;

                current = loaded;
                maxima  = configured;

                draw();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">The charging tickets could not be loaded: ${errorMessage(problem)}</div>
                    `);
            }

        }

        /**
         * Loaded anew - Reload - is what the station has, the form too, which a
         * draw on its own would leave as typed.
         */
        async function reload(): Promise<void> {
            await load();
            if (!cancelled)
                content.querySelectorAll('form').forEach(form => form.reset());
        }

        const release = unsaved.heldBy(() => anyFormTypedSinceDrawn(content));

        void load();

        return () => { cancelled = true; release(); };

    }

};
