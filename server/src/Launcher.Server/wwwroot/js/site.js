// Launcher — comportamento del portale. Nessuna dipendenza esterna; nessuno script inline (CSP).
(function () {
    "use strict";

    var $ = function (selector, root) { return (root || document).querySelector(selector); };
    var $$ = function (selector, root) { return Array.prototype.slice.call((root || document).querySelectorAll(selector)); };

    // ------------------------------------------------------------------ utilità

    function antiforgeryToken() {
        var input = $('input[name="__RequestVerificationToken"]');
        return input ? input.value : "";
    }

    function toast(message, kind) {
        var container = $(".toasts");
        if (!container) { return; }
        var el = document.createElement("div");
        el.className = "toast" + (kind ? " " + kind : "");
        el.textContent = message;
        container.appendChild(el);
        setTimeout(function () { el.remove(); }, kind === "error" ? 7000 : 4000);
    }

    async function readError(response) {
        try {
            var data = await response.json();
            return data.detail || data.title || ("Errore " + response.status);
        } catch (e) {
            if (response.status === 401) { return "Sessione scaduta: ricarica la pagina."; }
            if (response.status === 429) { return "Troppe richieste: attendi qualche minuto."; }
            return "Errore " + response.status;
        }
    }

    async function postJson(url, body) {
        var response = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": antiforgeryToken(),
                "X-Requested-With": "fetch"
            },
            body: JSON.stringify(body || {})
        });
        if (!response.ok) {
            var data = null;
            try { data = await response.clone().json(); } catch (e) { /* risposta non JSON */ }
            var error = new Error(await readError(response));
            // Avvisi del cliente da confermare prima di collegarsi (flag di Hudu).
            if (response.status === 409 && data && Array.isArray(data.confirm)) { error.confirm = data.confirm; }
            throw error;
        }
        return response.json();
    }

    // Come postJson, ma se il cliente ha avvisi da confermare li mostra e, confermati, ripete la richiesta
    // con i flag letti. null = il tecnico ha annullato.
    async function postConfirmingAlerts(url, body) {
        try {
            return await postJson(url, body);
        } catch (error) {
            if (!error.confirm) { throw error; }
            var confirmed = await confirmAlerts(error.confirm);
            if (!confirmed) { return null; }
            body.confirmedFlags = confirmed;
            return await postJson(url, body);
        }
    }

    function element(tag, className, text) {
        var el = document.createElement(tag);
        if (className) { el.className = className; }
        if (text) { el.textContent = text; }
        return el;
    }

    // Finestra con gli avvisi: solo testo (textContent), niente HTML che arriva da Hudu.
    function confirmAlerts(companies) {
        return new Promise(function (resolve) {
            var ids = [];
            var dialog = element("dialog", "modal modal-sm alert-confirm");
            dialog.setAttribute("aria-labelledby", "alert-confirm-title");
            var head = element("div", "modal-head");
            var title = element("h2", "modal-title", "Avviso sul cliente");
            title.id = "alert-confirm-title";
            head.appendChild(title);
            dialog.appendChild(head);

            var body = element("div", "alert-confirm-body");
            companies.forEach(function (company) {
                if (companies.length > 1) { body.appendChild(element("p", "alert-confirm-company", company.company)); }
                (company.alerts || []).forEach(function (alert) {
                    ids.push(alert.id);
                    var box = element("div", "flag-alert");
                    var line = element("div", "flag-alert-head");
                    line.appendChild(element("strong", null, alert.type));
                    var when = alert.createdAt ? new Date(alert.createdAt) : null;
                    var meta = (companies.length === 1 ? company.company : "")
                        + (when && !isNaN(when) ? (companies.length === 1 ? " · " : "") + when.toLocaleDateString("it-IT", { day: "numeric", month: "long", year: "numeric" }) : "");
                    if (meta) { line.appendChild(element("span", "muted small", meta)); }
                    box.appendChild(line);
                    if (alert.description) { box.appendChild(element("p", "flag-alert-text", alert.description)); }
                    body.appendChild(box);
                });
            });
            var check = element("label", "check");
            var box = element("input");
            box.type = "checkbox";
            check.appendChild(box);
            check.appendChild(element("span", null, "Ho letto l'avviso e voglio collegarmi comunque"));
            body.appendChild(check);
            dialog.appendChild(body);

            var foot = element("div", "modal-foot");
            var actions = element("div", "actions");
            var cancel = element("button", "btn btn-secondary", "Annulla");
            cancel.type = "button";
            var go = element("button", "btn btn-primary", "Collegati");
            go.type = "button";
            go.disabled = true;
            actions.appendChild(cancel);
            actions.appendChild(go);
            foot.appendChild(actions);
            dialog.appendChild(foot);

            var result = null;
            box.addEventListener("change", function () { go.disabled = !box.checked; });
            cancel.addEventListener("click", function () { dialog.close(); });
            go.addEventListener("click", function () { if (box.checked) { result = ids; dialog.close(); } });
            dialog.addEventListener("close", function () { dialog.remove(); resolve(result); });
            document.body.appendChild(dialog);
            dialog.showModal();
            cancel.focus();
        });
    }

    function busy(button, on) {
        if (!button) { return; }
        button.classList.toggle("is-busy", on);
    }

    // ------------------------------------------------------------------ tema

    function applyTheme(theme) {
        if (theme === "light" || theme === "dark") {
            document.documentElement.setAttribute("data-theme", theme);
        } else {
            document.documentElement.removeAttribute("data-theme");
        }
        try { localStorage.setItem("launcher-theme", theme); } catch (e) { /* ignorato */ }
        if (window.updateThemeColor) { window.updateThemeColor(); }
    }

    document.addEventListener("click", function (event) {
        var toggle = event.target.closest("[data-theme-toggle]");
        if (!toggle) { return; }
        var current = document.documentElement.getAttribute("data-theme") || "auto";
        var next = current === "auto" ? "light" : current === "light" ? "dark" : "auto";
        applyTheme(next);
        toast(next === "auto" ? "Tema: come il sistema" : next === "light" ? "Tema chiaro" : "Tema scuro");
    });

    // Riga nascosta sotto una riga di tabella (es. Rinomina): si apre e si chiude senza spostare le altre celle.
    document.addEventListener("click", function (event) {
        var toggle = event.target.closest("[data-toggle-row]");
        if (!toggle) { return; }
        var row = document.getElementById(toggle.getAttribute("data-toggle-row"));
        if (!row) { return; }
        row.hidden = !row.hidden;
        document.querySelectorAll('[data-toggle-row="' + row.id + '"][aria-expanded]').forEach(function (button) {
            button.setAttribute("aria-expanded", String(!row.hidden));
        });
        var input = $("input.input", row);
        if (!input) { return; }
        if (row.hidden) {
            input.value = input.defaultValue;
        } else {
            input.focus();
            input.select();
        }
    });

    // ------------------------------------------------------------------ ricerca

    var searchForm = $("[data-live-search]");
    var searchInput = searchForm ? $("input", searchForm) : null;
    var scopeButton = searchForm ? $("[data-search-scope]", searchForm) : null;
    var content = $("[data-content]");
    var searchTimer = null;
    var searchController = null;
    // Cliente aperto: la ricerca resta nel cliente finché non si sceglie "Cerca ovunque".
    var scopeId = searchForm ? searchForm.getAttribute("data-scope-id") || "" : "";

    function runSearch() {
        if (!content || !searchInput) { return; }
        var q = searchInput.value.trim();
        if (searchController) { searchController.abort(); }
        searchController = new AbortController();
        var params = "q=" + encodeURIComponent(q) + (scopeId ? "&c=" + encodeURIComponent(scopeId) : "");
        fetch("/?handler=Search&" + params, {
            credentials: "same-origin",
            headers: { "X-Requested-With": "fetch" },
            signal: searchController.signal
        }).then(function (response) {
            if (!response.ok) { throw new Error("Ricerca non riuscita"); }
            return response.text();
        }).then(function (html) {
            content.innerHTML = html;
            var url = "/";
            if (scopeId) { url += "?c=" + encodeURIComponent(scopeId) + (q ? "&q=" + encodeURIComponent(q) : ""); }
            else if (q) { url += "?q=" + encodeURIComponent(q); }
            history.replaceState(null, "", url);
            if (!scopeId) {
                $$(".company-item.active").forEach(function (a) { a.classList.remove("active"); });
            }
        }).catch(function (error) {
            if (error.name !== "AbortError") { toast(error.message, "error"); }
        });
    }

    function searchEverywhere() {
        scopeId = "";
        searchForm.classList.remove("has-scope");
        if (scopeButton) { scopeButton.hidden = true; }
        searchInput.placeholder = "Cerca cliente, server, IP…";
        searchInput.focus();
        if (searchInput.value.trim()) { runSearch(); }
    }

    if (searchInput && content) {
        searchInput.addEventListener("input", function () {
            clearTimeout(searchTimer);
            searchTimer = setTimeout(runSearch, 220);
        });
        searchForm.addEventListener("submit", function (event) {
            event.preventDefault();
            clearTimeout(searchTimer);
            runSearch();
        });
        document.addEventListener("click", function (event) {
            if (event.target.closest("[data-search-scope], [data-search-everywhere]")) { searchEverywhere(); }
        });
    }

    document.addEventListener("keydown", function (event) {
        var typing = /^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement.tagName);
        if (event.key === "/" && !typing && searchInput) {
            event.preventDefault();
            searchInput.focus();
            searchInput.select();
        } else if (event.key === "Escape" && document.activeElement === searchInput && searchInput.value) {
            searchInput.value = "";
            runSearch();
        }
    });

    // ------------------------------------------------------------------ filtro clienti

    var companyFilter = $("[data-company-filter]");
    if (companyFilter) {
        companyFilter.addEventListener("input", function () {
            var terms = companyFilter.value.toLowerCase().trim().split(/\s+/).filter(Boolean);
            $$("[data-company-list] .company-item").forEach(function (item) {
                var name = item.getAttribute("data-name") || "";
                item.hidden = !terms.every(function (t) { return name.indexOf(t) >= 0; });
            });
        });
    }

    // L'elenco dei clienti resta dov'era tra un clic e l'altro (ogni clic ricarica la pagina). Si
    // sposta solo se il cliente aperto non si vede, e muove solo l'elenco: scrollIntoView faceva
    // scorrere anche la pagina, nascondendo l'intestazione del cliente.
    var companyList = $("[data-company-list]");
    if (companyList) {
        try {
            var savedScroll = sessionStorage.getItem("launcher-company-scroll");
            if (savedScroll !== null) { companyList.scrollTop = parseInt(savedScroll, 10) || 0; }
        } catch (e) { /* sessionStorage non disponibile */ }

        var activeCompany = $(".company-item.active", companyList);
        if (activeCompany) {
            var itemBox = activeCompany.getBoundingClientRect();
            var listBox = companyList.getBoundingClientRect();
            if (itemBox.top < listBox.top || itemBox.bottom > listBox.bottom) {
                companyList.scrollTop += itemBox.top - listBox.top - companyList.clientHeight / 3;
            }
        }

        window.addEventListener("pagehide", function () {
            try { sessionStorage.setItem("launcher-company-scroll", String(companyList.scrollTop)); } catch (e) { /* ignorato */ }
        });
    }

    // ------------------------------------------------------------------ visibilità dei gruppi gestiti

    // Senza JavaScript il modulo funziona comunque: qui si salva senza ricaricare, tenendo posizione,
    // filtro e caselle. La risposta è la stessa pagina: se ne prende il contenuto aggiornato.
    var visibility = $("[data-visibility]");
    if (visibility) {
        var visibilitySaving = false;

        var visiblePicks = function (root) {
            return $$("[data-visibility-pick]", root).filter(function (b) { return !b.closest("[data-visibility-asset]").hidden; });
        };

        var renderVisibilityPicks = function () {
            var picked = $$("[data-visibility-pick]:checked", visibility).length;
            var bar = $("[data-visibility-bar]", visibility);
            document.body.classList.toggle("has-selection", picked > 0);
            if (bar) {
                bar.hidden = picked === 0;
                $(".selection-count", bar).textContent = picked === 1 ? "1 selezionato" : picked + " selezionati";
            }
            $$("[data-visibility-pick-all]", visibility).forEach(function (all) {
                var boxes = visiblePicks(all.closest(".section"));
                var on = boxes.filter(function (b) { return b.checked; }).length;
                all.checked = boxes.length > 0 && on === boxes.length;
                all.indeterminate = on > 0 && on < boxes.length;
            });
        };

        var filterVisibility = function () {
            var filter = $("[data-visibility-filter]", visibility);
            if (!filter) { return; }
            var terms = filter.value.toLowerCase().trim().split(/\s+/).filter(Boolean);
            $$("[data-visibility-asset]", visibility).forEach(function (row) {
                var text = $(".asset-main", row).textContent.toLowerCase();
                row.hidden = !terms.every(function (t) { return text.indexOf(t) >= 0; });
                // Un asset che non si vede non resta selezionato: la barra non cambia nulla di nascosto.
                if (row.hidden) { $("[data-visibility-pick]", row).checked = false; }
            });
            $$(".section", visibility).forEach(function (section) {
                section.hidden = $$("[data-visibility-asset]", section).every(function (row) { return row.hidden; });
            });
            renderVisibilityPicks();
        };

        visibility.addEventListener("input", function (event) {
            if (event.target.matches("[data-visibility-filter]")) { filterVisibility(); }
        });
        visibility.addEventListener("keydown", function (event) {
            // Invio nel filtro o su una casella non deve salvare nulla.
            if (event.key === "Enter" && event.target.matches("input")) { event.preventDefault(); }
        });
        visibility.addEventListener("change", function (event) {
            if (event.target.matches("[data-visibility-pick-all]")) {
                visiblePicks(event.target.closest(".section")).forEach(function (b) { b.checked = event.target.checked; });
            }
            renderVisibilityPicks();
        });
        visibility.addEventListener("click", function (event) {
            if (event.target.closest("[data-visibility-clear]")) {
                $$("[data-visibility-pick]", visibility).forEach(function (b) { b.checked = false; });
                renderVisibilityPicks();
            }
        });
        visibility.addEventListener("submit", async function (event) {
            var form = event.target;
            var button = event.submitter;
            if (!form.matches("[data-visibility-form]") || !button) { return; }
            event.preventDefault();
            if (visibilitySaving) { return; }
            visibilitySaving = true;
            var single = button.name === "toggle";
            var data = new FormData(form);
            data.set(button.name, button.value);
            var filterText = $("[data-visibility-filter]", form).value;
            var picked = single ? $$("[data-visibility-pick]:checked", form).map(function (b) { return b.value; }) : [];
            var key = button.getAttribute("data-visibility-key");
            busy(button, true);
            try {
                var response = await fetch(form.action || window.location.href, {
                    method: "POST", credentials: "same-origin", headers: { "X-Requested-With": "fetch" }, body: data
                });
                if (!response.ok) { throw new Error(await readError(response)); }
                var page = new DOMParser().parseFromString(await response.text(), "text/html");
                var fresh = $("[data-visibility]", page);
                // Sessione scaduta: la risposta è la pagina di accesso.
                if (!fresh) { window.location.reload(); return; }
                $$(".alert[role]", fresh).forEach(function (alert) {
                    toast(alert.textContent.trim(), alert.getAttribute("role") === "alert" ? "error" : "ok");
                    alert.remove();
                });
                visibility.replaceChildren.apply(visibility, Array.prototype.slice.call(fresh.childNodes));
                $$("[data-visibility-pick]", visibility).forEach(function (b) { b.checked = picked.indexOf(b.value) >= 0; });
                var filter = $("[data-visibility-filter]", visibility);
                if (filter) { filter.value = filterText; }
                filterVisibility();
                renderVisibilityPicks();
                var current = $("[data-company-list] .company-item.active");
                var updated = $("[data-company-list] .company-item.active", page);
                if (current && updated) { current.replaceChildren.apply(current, Array.prototype.slice.call(updated.childNodes)); }
                var same = key && $('[data-visibility-key="' + key + '"]', visibility);
                if (same) { same.focus({ preventScroll: true }); }
            } catch (error) {
                toast(error.message, "error");
                busy(button, false);
            } finally {
                visibilitySaving = false;
            }
        });
        // Il browser può ripristinare le caselle tornando indietro.
        window.addEventListener("pageshow", renderVisibilityPicks);
    }

    // ------------------------------------------------------------------ connessione

    // ------------------------------------------------------------------ selezione multipla

    // Asset selezionati (anche di clienti diversi): cache offline, modifica in blocco, nascondi.
    // La selezione resta passando da un cliente all'altro (sessionStorage della scheda).
    var offlineMax = parseInt(document.body.getAttribute("data-offline-max"), 10) || 0;
    var offlineMinutes = document.body.getAttribute("data-offline-minutes") || "60";
    var canEditConnections = document.body.getAttribute("data-can-edit") === "on";
    var selectionBar = null;
    var selection = {};
    try { selection = JSON.parse(sessionStorage.getItem("launcher-selection")) || {}; } catch (e) { /* ignorato */ }

    function saveSelection() {
        try { sessionStorage.setItem("launcher-selection", JSON.stringify(selection)); } catch (e) { /* ignorato */ }
    }

    function selectedIds() { return Object.keys(selection); }

    function isSelected(id) { return Object.prototype.hasOwnProperty.call(selection, id); }

    function clearSelection() {
        selection = {};
        saveSelection();
        renderSelection();
    }

    function buildSelectionBar() {
        var bar = document.createElement("div");
        bar.className = "selection-bar";
        var add = function (tag, className, text, attribute) {
            var el = document.createElement(tag);
            el.className = className;
            el.textContent = text;
            if (attribute) { el.type = "button"; el.setAttribute(attribute, ""); }
            bar.appendChild(el);
            return el;
        };
        add("span", "selection-count", "");
        if (offlineMax > 0) { add("button", "btn btn-primary btn-sm", "", "data-offline-prepare"); }
        // Modifiche solo se il gruppo può modificare le connessioni (il portale lo ricontrolla comunque).
        if (canEditConnections) {
            add("button", "btn btn-secondary btn-sm", "Modifica in blocco", "data-bulk-edit");
            add("button", "btn btn-secondary btn-sm", "Nascondi", "data-bulk-hide");
            add("button", "btn btn-secondary btn-sm", "Mostra", "data-bulk-show");
        }
        add("button", "btn btn-ghost btn-sm", "Deseleziona", "data-selection-clear");
        return bar;
    }

    function renderSelection() {
        // Le pagine con una selezione propria non mostrano quella degli asset.
        if ($("[data-visibility], .selection-bar[data-bulk-rows]")) { return; }
        $$("[data-pick]").forEach(function (box) { box.checked = isSelected(box.getAttribute("data-pick")); });
        $$("[data-pick-all]").forEach(function (all) {
            var boxes = $$("[data-pick]", all.closest(".section"));
            var picked = boxes.filter(function (b) { return b.checked; }).length;
            all.checked = boxes.length > 0 && picked === boxes.length;
            all.indeterminate = picked > 0 && picked < boxes.length;
        });
        var ids = selectedIds();
        document.body.classList.toggle("has-selection", ids.length > 0);
        if (ids.length === 0) {
            if (selectionBar) { selectionBar.remove(); selectionBar = null; }
            return;
        }
        if (!selectionBar) {
            selectionBar = buildSelectionBar();
            document.body.appendChild(selectionBar);
        }
        $(".selection-count", selectionBar).textContent = ids.length === 1 ? "1 selezionato" : ids.length + " selezionati";
        // "Nascondi" se tra i selezionati c'è un asset visibile, "Mostra" se ce n'è uno nascosto.
        var hiddenCount = ids.filter(function (id) { return selection[id].hidden === true; }).length;
        var hideButton = $("[data-bulk-hide]", selectionBar);
        var showButton = $("[data-bulk-show]", selectionBar);
        if (hideButton) { hideButton.hidden = hiddenCount === ids.length; }
        if (showButton) { showButton.hidden = hiddenCount === 0; }
        var offlineButton = $("[data-offline-prepare]", selectionBar);
        if (offlineButton) {
            var withoutIp = ids.filter(function (id) { return !selection[id].direct; }).length;
            offlineButton.textContent = "Offline " + ids.length + "/" + offlineMax;
            offlineButton.disabled = ids.length > offlineMax || withoutIp > 0;
            offlineButton.title = ids.length > offlineMax
                ? "Al massimo " + offlineMax + " asset nella cache offline"
                : withoutIp > 0
                    ? withoutIp + " asset senza indirizzo IP: non si possono usare offline"
                    : "Prepara nel Launcher per " + offlineMinutes + " minuti (connessione diretta, anche senza internet)";
        }
    }

    function select(box, on) {
        var id = box.getAttribute("data-pick");
        if (on) {
            selection[id] = {
                name: box.getAttribute("data-pick-name") || id,
                direct: box.getAttribute("data-pick-direct") === "true",
                hidden: box.getAttribute("data-pick-hidden") === "true"
            };
        } else {
            delete selection[id];
        }
    }

    renderSelection();
    // Le righe cambiano con la ricerca e con l'editor: si riallineano le spunte.
    if (content && window.MutationObserver) {
        new MutationObserver(function (records) {
            var rowsChanged = records.some(function (r) { return r.addedNodes.length > 0; });
            if (rowsChanged) { renderSelection(); }
        }).observe(content, { childList: true, subtree: true });
    }

    document.addEventListener("change", function (event) {
        var box = event.target.closest("[data-pick]");
        var all = event.target.closest("[data-pick-all]");
        if (box) {
            select(box, box.checked);
        } else if (all) {
            $$("[data-pick]", all.closest(".section")).forEach(function (b) { select(b, all.checked); });
        } else {
            return;
        }
        saveSelection();
        renderSelection();
    });

    async function postForm(url, values) {
        var data = new FormData();
        data.append("__RequestVerificationToken", antiforgeryToken());
        Object.keys(values).forEach(function (key) { data.append(key, values[key]); });
        var response = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: { "X-Requested-With": "fetch" },
            body: data
        });
        if (!response.ok) { throw new Error(await readError(response)); }
        return response.json();
    }

    document.addEventListener("click", async function (event) {
        if (event.target.closest("[data-selection-clear]")) {
            clearSelection();
            return;
        }
        var hide = event.target.closest("[data-bulk-hide]");
        var show = event.target.closest("[data-bulk-show]");
        if (hide || show) {
            var ids = selectedIds();
            if (hide && !window.confirm("Nascondere " + ids.length + " asset? Si possono ritrovare con \"Mostra anche gli asset nascosti\".")) { return; }
            var visibilityButton = hide || show;
            busy(visibilityButton, true);
            try {
                var result = await postForm("/?handler=Bulk", { AssetIds: ids.join(","), Visibility: hide ? "hide" : "show" });
                clearSelection();
                toast(result.message, "ok");
                setTimeout(function () { window.location.reload(); }, 600);
            } catch (error) {
                toast(error.message, "error");
            } finally {
                busy(visibilityButton, false);
            }
            return;
        }
        if (event.target.closest("[data-bulk-edit]")) {
            openDialogFrom("/?handler=BulkEditor&ids=" + encodeURIComponent(selectedIds().join(",")));
            return;
        }
        var button = event.target.closest("[data-offline-prepare]");
        if (!button || button.disabled) { return; }
        busy(button, true);
        try {
            var count = selectedIds().length;
            var offline = await postConfirmingAlerts("/api/offline", {
                assetIds: selectedIds().map(function (id) { return parseInt(id, 10); })
            });
            if (!offline) { return; }
            window.location.href = offline.url;
            clearSelection();
            toast(count + " asset inviati al Launcher: li trovi in \"Pronte offline\" per " + offlineMinutes + " minuti. Non chiudere il Launcher.", "ok");
        } catch (error) {
            toast(error.message, "error");
        } finally {
            busy(button, false);
        }
    });

    // Il pulsante di connessione chiede come collegarsi: tramite jump host RustDesk o diretta
    // (tecnico dal cliente o in VPN). L'ultima scelta viene proposta per prima.
    var connectMenu = null;

    function closeConnectMenu() {
        if (connectMenu) { connectMenu.remove(); connectMenu = null; }
    }

    async function startConnection(button, mode, anchor) {
        closeConnectMenu();
        var shown = anchor || button;
        busy(shown, true);
        try { localStorage.setItem("launcher-connect-mode", mode); } catch (e) { /* ignorato */ }
        try {
            var result = await postConfirmingAlerts("/api/connect", {
                assetId: parseInt(button.getAttribute("data-connect"), 10),
                key: button.getAttribute("data-key"),
                mode: mode
            });
            if (!result) { return; }
            window.location.href = result.url;
            toast("Apertura del Launcher… Se non succede nulla, installa Hudu Launcher per Windows.");
        } catch (error) {
            toast(error.message, "error");
        } finally {
            setTimeout(function () { busy(shown, false); }, 1500);
        }
    }

    function connectWith(button, anchor) {
        // RustDesk spento, o connessione/cliente "senza gateway": esiste solo la diretta, niente menu.
        if (document.body.getAttribute("data-rustdesk") === "off" || button.getAttribute("data-direct-only") === "true") {
            startConnection(button, "direct", anchor);
        } else {
            openConnectMenu(button, anchor);
        }
    }

    // icon: l'icona (svg) del pulsante di origine, copiata così com'è; nessun testo diventa un attributo.
    function menuItem(title, detail, enabled, icon) {
        var item = document.createElement("button");
        item.type = "button";
        item.className = "connect-option";
        item.setAttribute("role", "menuitem");
        item.disabled = !enabled;
        var strong = document.createElement("strong");
        if (icon) {
            strong.className = "connect-option-row";
            strong.appendChild(icon.cloneNode(true));
            strong.appendChild(document.createTextNode(title));
        } else {
            strong.textContent = title;
        }
        var small = document.createElement("span");
        small.textContent = detail;
        item.appendChild(strong);
        item.appendChild(small);
        return item;
    }

    function showMenu(anchor, focusIndex) {
        document.body.appendChild(connectMenu);
        placeConnectMenu(anchor);
        var buttons = $$(".connect-option", connectMenu);
        if (buttons[focusIndex]) { buttons[focusIndex].focus(); }
    }

    // "Altre connessioni": prima si sceglie la connessione, poi (come per le altre) jump host o diretta.
    function openMoreMenu(more) {
        closeConnectMenu();
        var list = more.parentNode.querySelector("[data-connect-more-list]");
        if (!list) { return; }
        connectMenu = document.createElement("div");
        connectMenu.className = "connect-menu";
        connectMenu.setAttribute("role", "menu");
        var first = -1;
        $$("[data-connect]", list).forEach(function (button, index) {
            var item = menuItem(button.textContent.trim(), button.getAttribute("data-target") || "", !button.disabled,
                button.querySelector("svg"));
            item.title = button.title;
            item.addEventListener("click", function (event) {
                event.stopPropagation();
                connectWith(button, more);
            });
            connectMenu.appendChild(item);
            if (first < 0 && !button.disabled) { first = index; }
        });
        showMenu(more, first);
    }

    function openConnectMenu(button, anchor) {
        anchor = anchor || button;
        closeConnectMenu();
        var gateway = button.getAttribute("data-gateway");
        var target = button.getAttribute("data-target") || "";
        var last = "gateway";
        try { last = localStorage.getItem("launcher-connect-mode") || "gateway"; } catch (e) { /* ignorato */ }

        connectMenu = document.createElement("div");
        connectMenu.className = "connect-menu";
        connectMenu.setAttribute("role", "menu");
        var options = [
            { mode: "gateway", title: "Tramite jump host", detail: gateway ? "RustDesk " + gateway : "nessun gateway disponibile", enabled: !!gateway },
            { mode: "direct", title: "Diretta", detail: target + " · dal cliente o in VPN", enabled: true }
        ];
        var title = document.createElement("div");
        title.className = "connect-option-head";
        title.textContent = button.textContent.trim();
        if (anchor !== button) { connectMenu.appendChild(title); }
        options.forEach(function (option) {
            var item = menuItem(option.title, option.detail, option.enabled);
            item.addEventListener("click", function (event) {
                event.stopPropagation();
                startConnection(button, option.mode, anchor);
            });
            connectMenu.appendChild(item);
        });
        var index = options.findIndex(function (o) { return o.mode === last && o.enabled; });
        if (index < 0) { index = options.findIndex(function (o) { return o.enabled; }); }
        showMenu(anchor, index);
    }

    // Il menu resta sempre dentro la finestra: sotto il pulsante se c'è spazio, altrimenti sopra
    // (le ultime righe dell'elenco sono vicine al fondo della pagina).
    function placeConnectMenu(button) {
        var rect = button.getBoundingClientRect();
        var width = connectMenu.offsetWidth;
        var height = connectMenu.offsetHeight;
        var left = Math.min(rect.right - width, window.innerWidth - width - 12);
        var below = rect.bottom + 6;
        var above = rect.top - 6 - height;
        var top = below + height <= window.innerHeight - 8 || above < 8 ? below : above;
        connectMenu.style.left = Math.max(12, left) + "px";
        connectMenu.style.top = Math.max(8, Math.min(top, window.innerHeight - height - 8)) + "px";
    }

    window.addEventListener("resize", closeConnectMenu);
    window.addEventListener("scroll", closeConnectMenu, true);

    document.addEventListener("click", function (event) {
        var more = event.target.closest("[data-connect-more]");
        if (more) {
            event.stopPropagation();
            openMoreMenu(more);
            return;
        }
        var button = event.target.closest("[data-connect]");
        if (button && !button.disabled) {
            event.stopPropagation();
            connectWith(button);
            return;
        }
        if (connectMenu && !event.target.closest(".connect-menu")) { closeConnectMenu(); }
    });

    document.addEventListener("keydown", function (event) {
        if (!connectMenu) { return; }
        if (event.key === "Escape") { closeConnectMenu(); }
        if (event.key === "ArrowDown" || event.key === "ArrowUp") {
            event.preventDefault();
            var items = $$(".connect-option:not([disabled])", connectMenu);
            var index = items.indexOf(document.activeElement);
            var next = items[(index + (event.key === "ArrowDown" ? 1 : items.length - 1)) % items.length];
            if (next) { next.focus(); }
        }
    });
    window.addEventListener("scroll", closeConnectMenu, { passive: true });

    document.addEventListener("click", async function (event) {
        var button = event.target.closest("[data-favorite]");
        if (!button) { return; }
        var id = button.getAttribute("data-favorite");
        try {
            var result = await postJson("/api/favorites/" + encodeURIComponent(id));
            $$('[data-favorite="' + id + '"]').forEach(function (b) {
                b.classList.toggle("on", result.favorite);
                b.setAttribute("aria-pressed", result.favorite ? "true" : "false");
            });
            toast(result.favorite ? "Aggiunto ai preferiti" : "Rimosso dai preferiti");
        } catch (error) {
            toast(error.message, "error");
        }
    });

    // ------------------------------------------------------------------ editor asset

    var dialog = $("[data-editor]");
    var dialogBody = $("[data-editor-body]");
    var peersLoaded = false;

    async function loadPeers() {
        if (peersLoaded) { return; }
        peersLoaded = true;
        try {
            var response = await fetch("/?handler=Peers", { credentials: "same-origin", headers: { "X-Requested-With": "fetch" } });
            if (!response.ok) { throw new Error(); }
            var peers = await response.json();
            var list = $("#peer-list");
            var fragment = document.createDocumentFragment();
            peers.forEach(function (peer) {
                var option = document.createElement("option");
                option.value = peer.label;
                if (peer.book) { option.label = peer.book; }
                fragment.appendChild(option);
            });
            list.appendChild(fragment);
            refreshSuggestions();
        } catch (e) {
            peersLoaded = false;
        }
    }

    // Firefox non aggiorna i suggerimenti di un campo se il suo elenco (datalist) cambia dopo che il
    // campo esiste: spegnere e riaccendere l'autocompletamento gli fa rileggere l'elenco.
    function refreshSuggestions() {
        $$("input[list]").forEach(function (input) {
            input.setAttribute("autocomplete", "off");
            input.removeAttribute("autocomplete");
        });
    }

    function openEditor(assetId) {
        openDialogFrom("/?handler=Editor&assetId=" + encodeURIComponent(assetId));
    }

    // Editor di un asset o modifica in blocco: HTML generato dal portale (Razor, già codificato).
    async function openDialogFrom(url) {
        if (!dialog) { return; }
        dialogBody.innerHTML = '<div class="modal-loading">Caricamento…</div>';
        dialog.showModal();
        loadPeers();
        try {
            var response = await fetch(url, {
                credentials: "same-origin",
                headers: { "X-Requested-With": "fetch" }
            });
            if (!response.ok) { throw new Error(await readError(response)); }
            dialogBody.innerHTML = await response.text();
            syncEditor();
            refreshSuggestions();
            var first = $("select, input:not([type=hidden])", dialogBody);
            if (first) { first.focus(); }
        } catch (error) {
            dialog.close();
            toast(error.message || "Impossibile aprire l'editor", "error");
        }
    }

    document.addEventListener("click", function (event) {
        var edit = event.target.closest("[data-edit]");
        if (edit) {
            openEditor(edit.getAttribute("data-edit"));
            return;
        }
        // Chiusura di qualsiasi finestra modale: pulsante di chiusura o clic sullo sfondo.
        var closer = event.target.closest("[data-close-modal]");
        var modal = closer ? closer.closest("dialog") : (event.target.tagName === "DIALOG" ? event.target : null);
        if (modal) { modal.close(); }
    });

    // ------------------------------------------------------------------ finestre e amministratori

    document.addEventListener("click", function (event) {
        var opener = event.target.closest("[data-open-dialog]");
        if (!opener) { return; }
        var target = document.getElementById(opener.getAttribute("data-open-dialog"));
        if (target && target.showModal) {
            target.showModal();
            var first = $("input:not([type=hidden])", target);
            if (first) { first.focus(); }
        }
    });

    // Elenchi a scelta multipla delle pagine admin: un campo di ricerca filtra le voci.
    document.addEventListener("input", function (event) {
        var filter = event.target.closest("[data-filter-options]");
        if (!filter) { return; }
        var select = document.getElementById(filter.getAttribute("data-filter-options"));
        if (!select) { return; }
        var terms = filter.value.toLowerCase().split(/\s+/).filter(Boolean);
        Array.prototype.forEach.call(select.options, function (option) {
            var text = option.textContent.toLowerCase();
            option.hidden = !terms.every(function (t) { return text.indexOf(t) >= 0; });
        });
    });

    // Tabelle filtrabili con una casella di ricerca (es. credenziali personali da salvare).
    document.addEventListener("input", function (event) {
        var filter = event.target.closest("[data-filter-rows]");
        if (!filter) { return; }
        var table = document.getElementById(filter.getAttribute("data-filter-rows"));
        if (!table) { return; }
        var terms = filter.value.toLowerCase().split(/\s+/).filter(Boolean);
        $$("tbody tr", table).forEach(function (row) {
            var text = row.textContent.toLowerCase();
            row.hidden = !terms.every(function (t) { return text.indexOf(t) >= 0; });
        });
    });

    // Credenziali personali: biglietto appena creato dal portale, si apre il Launcher per salvarla.
    // Il link è scritto dal server; qui si clicca soltanto, e solo se porta al Launcher.
    var launch = $("a[data-launch]");
    if (launch && launch.protocol === "hudulauncher:") {
        launch.click();
    }

    // "Sincronizza ora": apre il Launcher, poi la pagina si ricarica per mostrare l'esito.
    document.addEventListener("click", function (event) {
        var link = event.target.closest("a[data-reload-after]");
        if (!link) { return; }
        var delay = parseInt(link.getAttribute("data-reload-after"), 10) || 5000;
        window.setTimeout(function () { window.location.reload(); }, delay);
    });

    // Nuova credenziale personale: il nome si compila da cliente e tipo ("Cliente - Domain Admin") finché il
    // tecnico non lo scrive a mano; mostra anche quelle già create per i clienti scelti.
    var personalForm = $("[data-personal-form]");
    var personalNameTouched = false;
    function renderPersonalForm(event) {
        if (!personalForm) { return; }
        var select = $('select[name="companyIds"]', personalForm);
        var picked = Array.prototype.filter.call(select.options, function (o) { return o.selected; });
        var nameInput = $("[data-personal-name]", personalForm);
        var kind = $("[data-personal-kind]", personalForm).value;
        var many = picked.length > 1;
        if (event && event.target === nameInput) {
            // Scritto a mano: non si tocca più; svuotato, torna a compilarsi da solo.
            personalNameTouched = nameInput.value.trim() !== "";
        } else if (!personalNameTouched || (event && event.target.matches("[data-personal-kind]") && kind)) {
            var company = picked.length === 1 ? picked[0].textContent.trim() : "";
            nameInput.value = kind ? (company ? company + " - " + kind : kind) : (company ? company + " - " : "");
            personalNameTouched = false;
        }
        $("[data-personal-hint-one]", personalForm).hidden = many;
        $("[data-personal-hint-many]", personalForm).hidden = !many;
        var ids = picked.map(function (o) { return o.value; });
        var any = false;
        $$("[data-personal-existing] li", personalForm).forEach(function (item) {
            var companies = (item.getAttribute("data-companies") || "").split(",");
            var match = ids.some(function (id) { return companies.indexOf(id) >= 0; });
            item.hidden = !match;
            any = any || match;
        });
        $("[data-personal-existing]", personalForm).hidden = !any;
    }
    if (personalForm) {
        personalForm.addEventListener("change", renderPersonalForm);
        personalForm.addEventListener("input", function (event) {
            // Il filtro dei clienti non cambia la scelta: non serve ricalcolare il nome.
            if (!event.target.matches("[data-filter-options]")) { renderPersonalForm(event); }
        });
        renderPersonalForm();
    }

    // Scelte che si applicano subito (es. elenco dei consentiti o dei negati di un gruppo).
    document.addEventListener("change", function (event) {
        var form = event.target.closest("form[data-autosubmit]");
        if (form && event.target.matches("input[type=radio], select")) { form.requestSubmit(); }
    });

    // Righe selezionate di una tabella (utenti, clienti di una delega) e barra delle azioni.
    var bulkRows = $("[data-bulk-rows]");
    function renderBulkRows() {
        if (!bulkRows) { return; }
        var boxes = $$("[data-pick-row]");
        var picked = boxes.filter(function (b) { return b.checked; }).length;
        bulkRows.hidden = picked === 0;
        // La barra fissa in basso non deve coprire l'ultima riga.
        if (bulkRows.matches(".selection-bar")) { document.body.classList.toggle("has-selection", picked > 0); }
        $("[data-bulk-rows-count]", bulkRows).textContent = picked === 1 ? "1 selezionato" : picked + " selezionati";
        $$("[data-pick-all-rows]").forEach(function (all) {
            all.checked = boxes.length > 0 && picked === boxes.length;
            all.indeterminate = picked > 0 && picked < boxes.length;
        });
    }
    document.addEventListener("change", function (event) {
        if (event.target.closest("[data-pick-all-rows]")) {
            $$("[data-pick-row]").forEach(function (b) { b.checked = event.target.checked; });
        }
        if (event.target.closest("[data-pick-row], [data-pick-all-rows]")) { renderBulkRows(); }
        // Approvazione: il gruppo vale solo per i tecnici.
        var approve = event.target.closest("[data-approve-form]");
        if (approve && event.target.name === "admin") {
            var admin = $('input[name="admin"]:checked', approve).value === "true";
            $$(".approve-group select", approve).forEach(function (s) { s.disabled = admin; });
        }
    });
    renderBulkRows();

    function generatePassword() {
        // 20 caratteri senza simboli ambigui: sempre almeno una maiuscola, una minuscola e un numero.
        var sets = ["ABCDEFGHJKLMNPQRSTUVWXYZ", "abcdefghijkmnopqrstuvwxyz", "23456789"];
        var all = sets.join("") + "-_.!?";
        var random = new Uint32Array(20);
        crypto.getRandomValues(random);
        var chars = Array.prototype.map.call(random, function (n, i) {
            var pool = i < sets.length ? sets[i] : all;
            return pool[n % pool.length];
        });
        var order = new Uint32Array(chars.length);
        crypto.getRandomValues(order);
        for (var i = chars.length - 1; i > 0; i--) {
            var j = order[i] % (i + 1);
            var t = chars[i]; chars[i] = chars[j]; chars[j] = t;
        }
        return chars.join("");
    }

    document.addEventListener("click", function (event) {
        var button = event.target.closest("[data-generate-password]");
        if (!button) { return; }
        var input = $("input", button.parentElement);
        input.value = generatePassword();
        input.focus();
        input.select();
    });

    function syncBreakGlass(form) {
        var toggle = $("[data-breakglass-toggle]", form);
        var field = $("[data-breakglass-field]", form);
        var password = $("[data-breakglass-password]", form);
        if (!toggle || !field || !password) { return; }
        field.hidden = !toggle.checked;
        password.disabled = !toggle.checked;
    }

    $$("[data-breakglass-form]").forEach(syncBreakGlass);
    document.addEventListener("change", function (event) {
        if (event.target.matches("[data-breakglass-toggle]")) { syncBreakGlass(event.target.closest("form")); }
    });

    // ------------------------------------------------------------------ editor a schede

    var protocolIcons = { Rdp: "i-monitor", Ssh: "i-terminal", Telnet: "i-terminal", Http: "i-globe", Https: "i-globe",
        Winbox: "i-router", Oracle: "i-database", Tcp: "i-cable", Sftp: "i-folder", Scp: "i-folder", Ftp: "i-folder" };
    var defaultPorts = { Rdp: 3389, Ssh: 22, Telnet: 23, Http: 80, Https: 443, Winbox: 8291, Oracle: 1521, Sftp: 22, Scp: 22, Ftp: 21 };

    function tabFor(panel) {
        return panel ? $('[data-tab="' + panel.getAttribute("data-panel") + '"]', dialogBody) : null;
    }

    function selectTab(name) {
        $$("[data-tab]", dialogBody).forEach(function (tab) {
            var on = tab.getAttribute("data-tab") === name;
            tab.classList.toggle("is-active", on);
            tab.setAttribute("aria-selected", on ? "true" : "false");
        });
        $$("[data-panel]", dialogBody).forEach(function (panel) {
            panel.hidden = panel.getAttribute("data-panel") !== name;
        });
    }

    // Protocollo effettivo della scheda: quello scelto o, se "automatico", quello dedotto dal portale.
    function syncPanel(panel) {
        var select = panel ? $("[data-protocol]", panel) : null;
        if (!select) { return; }
        var protocol = select.value || select.getAttribute("data-auto-protocol") || "";
        // Solo i campi che servono a questo tipo di connessione (data-for = protocolli per cui si vede).
        $$("[data-for]", panel).forEach(function (element) {
            element.hidden = element.getAttribute("data-for").split(" ").indexOf(protocol) < 0;
        });
        $$("[data-not-for]", panel).forEach(function (element) {
            element.hidden = element.getAttribute("data-not-for").split(" ").indexOf(protocol) >= 0;
        });
        // Porta: con il protocollo automatico (o come in Hudu) il valore calcolato dal portale, altrimenti
        // il predefinito del protocollo scelto; "Altro" non ne ha uno.
        $$("[data-port-input]", panel).forEach(function (input) {
            if (!input.hasAttribute("data-placeholder-auto")) {
                input.setAttribute("data-placeholder-auto", input.getAttribute("placeholder") || "");
            }
            input.placeholder = !select.value ? input.getAttribute("data-placeholder-auto")
                : defaultPorts[protocol] ? "predefinita: " + defaultPorts[protocol] : "obbligatoria";
        });
        // Oracle: il nome del database è obbligatorio, quindi le avanzate si aprono da sole.
        var details = $("[data-advanced]", panel);
        if (details && protocol === "Oracle") { details.open = true; }
        var tab = tabFor(panel);
        var use = tab && !tab.classList.contains("is-muted") ? $("use", tab) : null;
        if (use && protocolIcons[protocol]) { use.setAttribute("href", "#" + protocolIcons[protocol]); }
    }

    function syncEditor() {
        $$("[data-panel]", dialogBody).forEach(syncPanel);
    }

    function newTabButton(index) {
        var button = document.createElement("button");
        button.type = "button";
        button.className = "conn-tab";
        button.setAttribute("role", "tab");
        button.setAttribute("aria-selected", "false");
        button.setAttribute("data-tab", "extra-" + index);
        var svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        var use = document.createElementNS("http://www.w3.org/2000/svg", "use");
        use.setAttribute("href", "#i-globe");
        svg.appendChild(use);
        var label = document.createElement("span");
        label.setAttribute("data-tab-label", "");
        label.textContent = "Nuova connessione";
        button.appendChild(svg);
        button.appendChild(label);
        return button;
    }

    document.addEventListener("click", function (event) {
        if (!dialogBody || !dialogBody.contains(event.target)) { return; }
        var tab = event.target.closest("[data-tab]");
        if (tab) {
            selectTab(tab.getAttribute("data-tab"));
            return;
        }
        var add = event.target.closest("[data-extra-add]");
        if (add) {
            var template = $("[data-extra-template]", dialogBody);
            var index = parseInt(add.getAttribute("data-next-index"), 10) || 0;
            add.setAttribute("data-next-index", String(index + 1));
            var html = template.innerHTML.replace(/__i__/g, String(index));
            // HTML del <template> generato dal server (Razor, già codificato); __i__ è solo un indice numerico.
            // nosemgrep: typescript.react.security.audit.react-unsanitized-method.react-unsanitized-method
            template.insertAdjacentHTML("beforebegin", html);
            add.parentNode.insertBefore(newTabButton(index), $('[data-tab="console"]', dialogBody) || add);
            var panel = $('[data-panel="extra-' + index + '"]', dialogBody);
            syncPanel(panel);
            selectTab("extra-" + index);
            var input = $("[data-label-input]", panel);
            if (input) { input.focus(); }
            return;
        }
        var remove = event.target.closest("[data-extra-delete]");
        if (remove) {
            var row = remove.closest("[data-extra-row]");
            var rowTab = tabFor(row);
            // Si segna da togliere al salvataggio senza toglierla dal modulo: gli indici Extras[n]
            // devono restare consecutivi, altrimenti il portale ignora le schede che seguono.
            $("[data-extra-remove]", row).value = "true";
            row.classList.add("is-removed");
            row.hidden = true;
            row.removeAttribute("data-panel");
            if (rowTab) { rowTab.parentNode.removeChild(rowTab); }
            selectTab("primary");
            return;
        }
        var reset = event.target.closest("[data-console-reset]");
        if (reset) {
            var consolePanel = reset.closest("[data-console-panel]");
            $$("input:not([type=hidden]):not([type=checkbox])", consolePanel).forEach(function (field) { field.value = ""; });
            $$("select", consolePanel).forEach(function (field) {
                field.selectedIndex = 0;
                field.classList.remove("is-overridden");
            });
            var hide = $("[data-console-hide]", consolePanel);
            if (hide && hide.checked) {
                hide.checked = false;
                hide.dispatchEvent(new Event("change", { bubbles: true }));
            }
            syncPanel(consolePanel);
            var consoleLabel = $("[data-tab-label]", tabFor(consolePanel));
            if (consoleLabel) { consoleLabel.textContent = "Console"; }
            toast("Console come in Hudu: salva per confermare.");
        }
    });

    document.addEventListener("input", function (event) {
        var input = event.target.closest("[data-label-input]");
        if (!input || !dialogBody || !dialogBody.contains(input)) { return; }
        var label = $("[data-tab-label]", tabFor(input.closest("[data-panel]")));
        if (label) { label.textContent = input.value.trim() || input.getAttribute("data-label-default") || "Nuova connessione"; }
    });

    // "Nessun gateway" (scheda dell'editor o cliente): il campo del gateway non serve e non si invia.
    document.addEventListener("change", function (event) {
        var box = event.target.closest("[data-no-gateway]");
        if (!box) { return; }
        var scope = box.closest(".field, form");
        var input = scope ? scope.querySelector("[data-peer-input]") : null;
        if (input) {
            input.disabled = box.checked;
            if (box.checked) { input.value = ""; }
        }
    });

    document.addEventListener("change", function (event) {
        if (!dialogBody || !dialogBody.contains(event.target)) { return; }
        if (event.target.matches("[data-protocol]")) {
            syncPanel(event.target.closest("[data-panel]"));
        }
        if (event.target.matches("[data-advanced] select") && !/DatabaseKind$/.test(event.target.name)) {
            event.target.classList.toggle("is-overridden", event.target.value !== "");
        }
        if (event.target.matches("[data-console-hide]")) {
            var tab = tabFor(event.target.closest("[data-panel]"));
            if (tab) {
                tab.classList.toggle("is-muted", event.target.checked);
                $("use", tab).setAttribute("href", event.target.checked ? "#i-eye-off" : "#i-shield");
            }
        }
    });

    document.addEventListener("submit", async function (event) {
        var form = event.target;
        if (form.matches("[data-confirm]") && !window.confirm(form.getAttribute("data-confirm"))) {
            event.preventDefault();
            return;
        }
        var submitter = event.submitter;
        if (submitter && submitter.hasAttribute("data-confirm-click") && !window.confirm(submitter.getAttribute("data-confirm-click"))) {
            event.preventDefault();
            return;
        }
        if (form.matches("[data-bulk-form]")) {
            event.preventDefault();
            submitBulk(form);
            return;
        }
        if (!form.matches("[data-editor-form]")) { return; }
        event.preventDefault();
        var submit = $('button[type="submit"]', form);
        busy(submit, true);
        var assetId = $('input[name="AssetId"]', form).value;
        var inList = !!$('article[data-asset-id="' + assetId + '"] .chip-link');
        try {
            var response = await fetch(form.getAttribute("action") + (inList ? "&context=list" : ""), {
                method: "POST",
                credentials: "same-origin",
                headers: { "X-Requested-With": "fetch" },
                body: new FormData(form)
            });
            var html = await response.text();
            if (response.status === 422) {
                dialogBody.innerHTML = html;
                syncEditor();
                return;
            }
            if (!response.ok) { throw new Error("Salvataggio non riuscito (" + response.status + ")"); }
            $$('article[data-asset-id="' + assetId + '"]').forEach(function (article) {
                // Riga restituita dal portale stesso (vista Razor con codifica HTML); la CSP blocca comunque gli script inline.
                // nosemgrep: typescript.react.security.audit.react-unsanitized-method.react-unsanitized-method
                article.insertAdjacentHTML("afterend", html);
                var updated = article.nextElementSibling;
                article.remove();
                if (updated) { updated.classList.add("is-updated"); }
            });
            dialog.close();
            toast("Salvato", "ok");
        } catch (error) {
            toast(error.message, "error");
        } finally {
            busy(submit, false);
        }
    });

    async function submitBulk(form) {
        var submit = $('button[type="submit"]', form);
        busy(submit, true);
        try {
            var response = await fetch(form.getAttribute("action"), {
                method: "POST",
                credentials: "same-origin",
                headers: { "X-Requested-With": "fetch" },
                body: new FormData(form)
            });
            if (response.status === 422) {
                dialogBody.innerHTML = await response.text();
                return;
            }
            if (!response.ok) { throw new Error(await readError(response)); }
            var result = await response.json();
            dialog.close();
            clearSelection();
            toast(result.message, "ok");
            setTimeout(function () { window.location.reload(); }, 600);
        } catch (error) {
            toast(error.message, "error");
        } finally {
            busy(submit, false);
        }
    }

    // Modifica in blocco: scrivere un gateway sceglie "Imposta".
    document.addEventListener("input", function (event) {
        var input = event.target.closest("[data-bulk-gateway]");
        if (!input) { return; }
        var mode = $('select[name="GatewayMode"]', input.closest("form"));
        if (mode && input.value.trim()) { mode.value = "set"; }
    });

    // Rubrica RustDesk per tutti i campi gateway (editor e gateway del cliente): si carica al primo uso.
    document.addEventListener("focusin", function (event) {
        if (event.target.closest("[data-peer-input]")) { loadPeers(); }
    });

    // I campi gateway accettano "ID — nome": al cambio si lascia solo l'ID visibile per chiarezza.
    document.addEventListener("change", function (event) {
        var input = event.target.closest("[data-peer-input]");
        if (input && input.value.indexOf(" — ") > 0) {
            input.value = input.value.split(" — ")[0].trim();
        }
    });
})();
