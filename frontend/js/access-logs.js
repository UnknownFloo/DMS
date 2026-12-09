(function () {
    const rows = document.getElementById('accessLogRows');
    const summary = document.getElementById('accessLogSummary');
    const search = document.getElementById('accessLogSearch');
    const status = document.getElementById('accessLogStatus');
    const refresh = document.getElementById('refreshAccessLogs');

    function formatTimestamp(value) {
        const date = new Date(value);
        return Number.isNaN(date.getTime()) ? String(value) : date.toLocaleString();
    }

    function statusClass(code) {
        if (code >= 200 && code < 300) return 'success';
        if (code >= 400 && code < 500) return 'warning';
        if (code >= 500) return 'error';
        return 'neutral';
    }

    async function loadEntries() {
        rows.innerHTML = '<tr><td colspan="8" class="access-log-loading">Loading entries…</td></tr>';
        const params = new URLSearchParams({ limit: '100' });
        if (search.value.trim()) params.set('q', search.value.trim());
        if (status.value) params.set('status', status.value);

        try {
            const response = await fetch(`/api/access-logs?${params}`, { cache: 'no-store' });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const result = await response.json();
            const entries = Array.isArray(result.entries) ? result.entries : [];
            summary.textContent = `${result.total || 0} persisted entry/entries · showing latest ${entries.length}`;

            if (!entries.length) {
                rows.innerHTML = '<tr><td colspan="8" class="access-log-empty">No access-log entries found.</td></tr>';
                return;
            }

            rows.innerHTML = entries.map(entry => `
                <tr>
                    <td data-label="Timestamp"><time>${escape(formatTimestamp(entry.logTimestampUtc))}</time></td>
                    <td data-label="Source"><strong>${escape(entry.sourceSystem)}</strong></td>
                    <td data-label="User">${escape(entry.userName)}</td>
                    <td data-label="Action"><span class="access-log-action">${escape(entry.action)}</span></td>
                    <td data-label="Resource"><code>${escape(entry.resource)}</code></td>
                    <td data-label="Status"><span class="access-log-status ${statusClass(entry.statusCode)}">${escape(entry.statusCode)}</span></td>
                    <td data-label="IP">${escape(entry.ipAddress || '—')}</td>
                    <td data-label="XML File"><span class="access-log-file">${escape(entry.sourceFile)}</span></td>
                </tr>`).join('');
        } catch (error) {
            summary.textContent = 'Access-log entries could not be loaded.';
            rows.innerHTML = `<tr><td colspan="8" class="access-log-empty error">${escape(error.message)}</td></tr>`;
        }
    }

    let searchTimer;
    search.addEventListener('input', () => {
        clearTimeout(searchTimer);
        searchTimer = setTimeout(loadEntries, 250);
    });
    status.addEventListener('change', loadEntries);
    refresh.addEventListener('click', loadEntries);
    document.addEventListener('DOMContentLoaded', loadEntries);
})();
