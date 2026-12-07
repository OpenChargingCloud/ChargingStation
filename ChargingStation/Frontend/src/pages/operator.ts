import { api, type LogoState, type OperatorConfiguration, type OperatorUpdate } from '../api/client';
import { auth } from '../auth';
import { toURL } from '@node/basePath';
import { must } from '@node/html';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { errorMessage, field, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, type TemplateResult } from '@node/view';

/**
 * Who runs this station - the "operator" section of its configuration: its
 * name, as the display shows it over a session paid for at the screen; the
 * language the display speaks; and who it is in the roaming networks, its
 * party id ("DE*GEF") and the country the station stands in, which is who the
 * station is to a charging ticket - and its own id there ("DE*GEF*S2"), which
 * its challenge to an app names it by. Those five are changed here, each taken
 * at once and written to the configuration file.
 *
 * Its logo and the e-mobility providers it knows are only shown: a logo is a
 * file put up over SFTP, in /logos - or what the configuration file says where
 * there is none -, and the providers, and what becomes of a card while the
 * back end cannot be asked, are the configuration file's to say.
 */
export const operatorPage: Page = {

    title: 'Operator',

    render({ root }) {

        const content = shell(root, {
            active:    '/configuration/operator',
            title:     'Operator',
            subtitle:  'Who runs this station: its name, the language of the display, and who it is in the roaming networks.',
            actions:   reloadButton(() => reload())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayChange = auth.can('operator', 'edit');

        let cancelled = false;
        let current: OperatorConfiguration | null = null;


        function draw(): void {

            if (current === null)
                return;

            const operator = current;

            render(content, html`

                ${mayChange ? nothing : html`
                    <div class="notice">${mayButNot('look at who runs the station', 'change it')}</div>
                `}

                <div class="cards">
                    ${operatorCard(operator)}
                    ${shownCard(operator)}
                </div>

            `);

        }


        /** The five fields changed here: the form. */
        function operatorCard(Operator: OperatorConfiguration): TemplateResult {

            return html`
                <section class="card">

                    <h2><i class="fa-solid fa-building"></i> Operator</h2>

                    <form id="operator-form" class="form-stack" @submit=${(event: SubmitEvent) => { event.preventDefault(); void save(); }}>

                        <label>Name
                            <input type="text" name="name" maxlength="${Operator.limits.name}"
                                   value="${Operator.name ?? ''}" placeholder="GraphDefined"
                                   ?disabled=${!mayChange} />
                            <span class="hint">
                                What the display shows over a session that has no provider - one paid for at the
                                screen. At most ${Operator.limits.name} characters; empty is none.
                            </span>
                        </label>

                        <label>Language
                            <input type="text" name="language" maxlength="${Operator.limits.language}"
                                   value="${Operator.language ?? ''}" placeholder="de"
                                   ?disabled=${!mayChange} />
                            <span class="hint">
                                What the display speaks, as a language tag: "de", "de-AT", "en" - its own words, and a
                                message of the back end in that language where it sent one. Empty is English, and a
                                message in the language it came in first.
                            </span>
                        </label>

                        <label>Party ID
                            <input type="text" name="partyId" maxlength="6"
                                   value="${Operator.partyId ?? ''}" placeholder="DE*GEF"
                                   ?disabled=${!mayChange} />
                            <span class="hint">
                                The operator as its party in the roaming networks: two letters of its country, "*" and
                                three letters or digits. Who the station is to a charging ticket - without one, it starts
                                no charge on a ticket by itself.
                            </span>
                        </label>

                        <label>Country
                            <input type="text" name="country" maxlength="2"
                                   value="${Operator.country ?? ''}" placeholder="DE"
                                   ?disabled=${!mayChange} />
                            <span class="hint">
                                The country the station stands in, two letters as ISO 3166-1 writes them - not necessarily
                                the one of the party ID: an operator runs stations abroad, too.
                            </span>
                        </label>

                        <label>Station ID
                            <input type="text" name="stationId" maxlength="${Operator.limits.stationId}"
                                   value="${Operator.stationId ?? ''}" placeholder="DE*GEF*S2"
                                   ?disabled=${!mayChange} />
                            <span class="hint">
                                The station's own id in the roaming networks: what the challenge it signs for an app,
                                before the app hands it a charging ticket, names it by. Printable characters without
                                spaces, at most ${Operator.limits.stationId}. Without one, it signs no challenge.
                            </span>
                        </label>

                        ${mayChange
                              ? html`
                                  <div class="form-actions">
                                      <button type="submit" class="btn primary">Save</button>
                                      <span class="form-notice" role="status"></span>
                                      <span class="form-error"  role="alert"></span>
                                  </div>
                                `
                              : nothing}

                        <p class="hint" id="operator-tickets">
                            ${Operator.tickets.complete
                                  ? html`<strong>Starts a charge on a ticket by itself</strong>, as ${Operator.partyId}${Operator.country === null ? nothing : html` in ${Operator.country}`}.`
                                  : html`<strong>Starts no charge on a ticket by itself:</strong> ${Operator.tickets.why}`}
                            See <a href="${toURL('/configuration/tickets')}">Tickets</a>.
                        </p>

                        <span class="hint">Saved to ${Operator.file}, and taken at once.</span>

                    </form>

                </section>
            `;

        }

        /** What is only shown here: the logo, the providers, offline cards. */
        function shownCard(Operator: OperatorConfiguration): TemplateResult {

            return html`
                <section class="card" id="operator-shown">

                    <h2><i class="fa-solid fa-image"></i> Logo and providers</h2>

                    <div class="kv"><span class="k">Logo</span><span class="v" id="operator-logo">${logoSaid(Operator.logo)}</span></div>
                    <div class="kv"><span class="k">Offline cards</span><span class="v">${Operator.offlineCards === 'allow'
                                                                                              ? 'a card starts a session while the back end cannot be asked'
                                                                                              : 'no card starts a session while the back end cannot be asked'}</span></div>

                    ${Operator.emps.length === 0
                          ? html`<p class="muted small">This station knows no e-mobility provider.</p>`
                          : html`
                              <div class="table-scroll">
                                  <table class="records" id="operator-providers">
                                      <thead>
                                          <tr><th>ID</th><th>Name</th><th>Cards</th><th>Logo</th></tr>
                                      </thead>
                                      <tbody>
                                          ${Operator.emps.map(provider => html`
                                              <tr>
                                                  <td>${provider.id}</td>
                                                  <td>${provider.name}</td>
                                                  <td>${provider.tokenPrefixes.length === 0 ? '-' : provider.tokenPrefixes.join(', ')}</td>
                                                  <td>${logoSaid(provider.logo)}</td>
                                              </tr>
                                          `)}
                                      </tbody>
                                  </table>
                              </div>
                            `}

                    <p class="hint">
                        Not changed here. A logo is a file put up over SFTP - the operator's as
                        <code>/logos/operator.svg</code> or <code>.png</code>, a provider's in <code>/logos/providers</code>
                        under its ID -, which wins over the configuration file's <code>logo</code>. The providers and
                        <code>offlineCards</code> are the configuration file's: <code>operator.emps</code> and
                        <code>operator.offlineCards</code>.
                    </p>

                </section>
            `;

        }

        /** A logo, in words. */
        function logoSaid(Logo: LogoState): string {
            return Logo.file     !== null ? `the file ${Logo.file}, put up over SFTP`
                 : Logo.embedded          ? 'a picture held in the configuration file'
                 : Logo.url      !== null ? Logo.url
                 : 'none';
        }


        /**
         * The form saved: all five fields, an empty one taken away - and drawn
         * again as the station took them.
         */
        async function save(): Promise<void> {

            const form   = must<HTMLFormElement>(content, '#operator-form');
            const note   = must<HTMLElement>(form, '.form-notice');
            const error  = must<HTMLElement>(form, '.form-error');

            note.textContent   = '';
            error.textContent  = '';

            // Read before whileSaving switches the form off: a disabled field
            // is left out of a FormData.
            const or = (name: string) => field(form, name) === '' ? null : field(form, name);

            const update: OperatorUpdate = {
                name:      or('name'),
                language:  or('language'),
                partyId:   or('partyId')?.toUpperCase() ?? null,
                country:   or('country')?.toUpperCase() ?? null,
                stationId: or('stationId')
            };

            try
            {

                current = await whileSaving(form, note, () => api.operator.save(update));

                if (cancelled)
                    return;

                draw();

                // A draw leaves a form as it is typed into; the one saved goes
                // back to what it says now - the station's answer.
                form.reset();

                note.textContent = 'Saved.';

            }
            catch (problem)
            {
                if (!cancelled)
                    error.textContent = errorMessage(problem);
            }

        }


        async function load(): Promise<void> {

            try
            {

                const loaded = await api.operator.get();

                if (cancelled)
                    return;

                current = loaded;
                draw();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">Who runs the station could not be loaded: ${errorMessage(problem)}</div>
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
