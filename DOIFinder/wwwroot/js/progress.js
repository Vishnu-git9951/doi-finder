window.pollJobProgress = function (jobId, callbacks) {
    const safeId = encodeURIComponent(jobId);

    async function poll() {
        try {
            const res = await fetch(`/api/jobs/${safeId}`);
            const p   = await res.json();
            if (!res.ok || p.error) throw new Error(p.error || 'Failed to read progress.');

            const pct = p.total > 0 ? Math.round((p.processed / p.total) * 100) : 0;

            if (typeof callbacks.onProgress === 'function') callbacks.onProgress(p, pct);

            if (p.completed) {
                if (typeof callbacks.onComplete === 'function') callbacks.onComplete(p, safeId);
                return;
            }
            setTimeout(poll, 1000);
        } catch (err) {
            if (typeof callbacks.onError === 'function') callbacks.onError(err.message);
        }
    }

    poll();
};

(() => {
    if (typeof jobId === 'undefined') return;

    const $ = id => document.getElementById(id);
    const progressBar     = $('progressBar');
    const progressPercent = $('progressPercent');
    const progressMessage = $('progressMessage');
    const completedPanel  = $('completedPanel');
    const errorPanel      = $('errorPanel');

    window.pollJobProgress(jobId, {
        onProgress(p, pct) {
            $('statTotal').textContent     = p.total;
            $('statProcessed').textContent = p.processed;
            $('statFailed').textContent    = p.failed;
            progressBar.style.width        = pct + '%';
            progressBar.setAttribute('aria-valuenow', pct);
            progressPercent.textContent    = pct + '%';
            progressMessage.textContent    = `Processed ${p.processed} of ${p.total}${p.failed > 0 ? ` — ${p.failed} failed` : ''}`;
        },
        onComplete(p, safeId) {
            progressBar.style.width      = '100%';
            progressBar.className        = 'progress-bar bg-success';
            progressPercent.textContent  = '100%';
            progressMessage.textContent  = 'Processing complete!';
            completedPanel.style.display = 'block';
            $('completedMessage').textContent = `${p.processed} of ${p.total} references processed${p.failed > 0 ? `, ${p.failed} could not find DOI` : ' successfully'}.`;
            $('downloadLink').href = `/api/download/${safeId}`;

            // Fetch and render references table
            fetch(`/api/jobs/${safeId}/references`)
                .then(r => r.json())
                .then(refs => {
                    const tbody   = $('liveResultsBody');
                    const card    = $('resultsCard');
                    const countEl = $('resultCount');
                    if (!tbody || !card) return;
                    card.style.display = 'block';
                    if (countEl) countEl.textContent = refs.length;
                    tbody.innerHTML = refs.map(r => {
                        const doiHtml = r.doi
                            ? `<a href="https://doi.org/${r.doi}" target="_blank" rel="noopener" class="text-break">${r.doi}</a>`
                            : '<span class="text-muted">—</span>';
                        const badge = r.status === 'Found'
                            ? '<span class="badge bg-success">Found</span>'
                            : '<span class="badge bg-danger">Not found</span>';
                        return `<tr class="${r.status !== 'Found' ? 'table-warning' : ''}">
                            <td>${r.index}</td>
                            <td class="text-break small">${r.text.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;')}</td>
                            <td class="small">${doiHtml}</td>
                            <td>${badge}</td>
                        </tr>`;
                    }).join('');
                    card.scrollIntoView({ behavior: 'smooth', block: 'start' });
                })
                .catch(() => {});
        },
        onError(msg) {
            if (errorPanel) {
                errorPanel.style.display = 'block';
                $('errorMessage').textContent = msg;
            }
        }
    });
})();
