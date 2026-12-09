// Shared navbar Ready button: runs service checks and shows component status plus application log entries.
(function () {
    function escapeHtml(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#039;');
    }

    function formatTime(value) {
        if (!value) return '';
        const date = new Date(value);
        return Number.isNaN(date.getTime()) ? String(value) : date.toLocaleString();
    }

    function ensureModal() {
        let modal = document.getElementById('readyStatusModal');
        if (modal) return modal;

        modal = document.createElement('div');
        modal.id = 'readyStatusModal';
        modal.className = 'modal-overlay ready-status-modal';
        modal.innerHTML = `
            <section class="ready-status-dialog" role="dialog" aria-modal="true" aria-labelledby="readyStatusTitle">
                <div class="ready-status-header">
                    <div>
                        <span class="eyebrow">system status</span>
                        <h2 id="readyStatusTitle">Checking services…</h2>
                    </div>
                    <button type="button" class="ready-status-close" aria-label="Close status">×</button>
                </div>
                <div id="readyStatusChecks" class="ready-status-checks"><div class="ready-status-loading">Running diagnostics…</div></div>
                <div class="ready-log-header"><strong>Application log</strong><button type="button" id="readyRefreshButton" class="btn btn-secondary btn-small">Refresh</button></div>
                <div id="readyStatusLog" class="ready-status-log"><div class="ready-status-loading">Loading log…</div></div>
            </section>`;
        document.body.appendChild(modal);

        modal.querySelector('.ready-status-close').addEventListener('click', () => modal.classList.remove('visible'));
        modal.addEventListener('click', event => {
            if (event.target === modal) modal.classList.remove('visible');
        });
        return modal;
    }

    function setButtonState(button, state) {
        button.classList.remove('status-ready', 'status-issues', 'status-loading');
        button.classList.add(state === 'ready' ? 'status-ready' : state === 'issues' ? 'status-issues' : 'status-loading');
        const dot = button.querySelector('.status-dot');
        if (dot) dot.className = 'status-dot';
        button.innerHTML = `<span class="status-dot"></span>${state === 'ready' ? 'Ready' : state === 'issues' ? 'Issues' : 'Checking'}`;
        button.setAttribute('aria-label', state === 'ready' ? 'All services ready' : state === 'issues' ? 'Some services have issues' : 'Checking services');
    }

    async function loadStatus(button) {
        const modal = ensureModal();
        modal.classList.add('visible');
        setButtonState(button, 'loading');
        document.getElementById('readyStatusTitle').textContent = 'Checking services…';
        document.getElementById('readyStatusChecks').innerHTML = '<div class="ready-status-loading">Running diagnostics…</div>';

        try {
            const response = await fetch(`/api/diagnostics/readiness`, { cache: 'no-store' });
            if (!response.ok) throw new Error(`HTTP ${response.status}: readiness check failed`);
            const result = await response.json();

            setButtonState(button, result.status === 'ready' ? 'ready' : 'issues');
            document.getElementById('readyStatusTitle').textContent = result.status === 'ready'
                ? 'All systems ready'
                : 'One or more services need attention';

            const checks = Array.isArray(result.checks) ? result.checks : [];
            document.getElementById('readyStatusChecks').innerHTML = checks.map(check => `
                <div class="ready-status-check ${check.status === 'ok' ? 'ok' : 'error'}">
                    <span class="ready-status-icon">${check.status === 'ok' ? '✓' : '!'}</span>
                    <div>
                        <strong>${escapeHtml(check.name)}</strong>
                        <span>${escapeHtml(check.message)}</span>
                        ${check.name === 'XML batch' ? `<a class="ready-access-log-link" href="${window.location.pathname.includes('/pages/') ? 'access-logs.html' : 'pages/access-logs.html'}">View persisted entries →</a>` : ''}
                    </div>
                </div>`).join('') || '<div class="ready-status-loading">No service checks returned.</div>';

            const entries = Array.isArray(result.log) ? result.log : [];
            document.getElementById('readyStatusLog').innerHTML = entries.length
                ? entries.map(entry => `
                    <div class="ready-log-entry ${escapeHtml(entry.level || 'info')}">
                        <time>${escapeHtml(formatTime(entry.timestampUtc))}</time>
                        <span class="ready-log-level">${escapeHtml(entry.level || 'info')}</span>
                        <strong>${escapeHtml(entry.component)}</strong>
                        <span>${escapeHtml(entry.message)}</span>
                    </div>`).join('')
                : '<div class="ready-status-loading">No application log entries yet.</div>';
        } catch (error) {
            setButtonState(button, 'issues');
            document.getElementById('readyStatusTitle').textContent = 'API is unavailable';
            document.getElementById('readyStatusChecks').innerHTML = `
                <div class="ready-status-check error">
                    <span class="ready-status-icon">!</span>
                    <div><strong>Paperless API</strong><span>${escapeHtml(error.message)}</span></div>
                </div>`;
            document.getElementById('readyStatusLog').innerHTML = `
                <div class="ready-log-entry error"><time>${escapeHtml(new Date().toLocaleString())}</time>
                <span class="ready-log-level">error</span><strong>Frontend</strong>
                <span>${escapeHtml(error.message)}</span></div>`;
        }
    }

    document.addEventListener('DOMContentLoaded', () => {
        document.querySelectorAll('.status-pill').forEach(button => {
            if (button.tagName === 'SPAN') {
                const replacement = document.createElement('button');
                replacement.type = 'button';
                replacement.className = button.className;
                replacement.innerHTML = '<span class="status-dot"></span>Ready';
                button.replaceWith(replacement);
                button = replacement;
            }
            button.addEventListener('click', () => loadStatus(button));
        });

        const modal = ensureModal();
        modal.classList.remove('visible');
        modal.querySelector('#readyRefreshButton').addEventListener('click', () => {
            const button = document.querySelector('.status-pill');
            if (button) loadStatus(button);
        });
    });
})();
