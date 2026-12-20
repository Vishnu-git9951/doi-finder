(() => {
    const $ = id => document.getElementById(id);
    const uploadForm = $('uploadForm');
    if (!uploadForm) return;

    const fileInput        = $('fileInput');
    const dropZone         = $('dropZone');
    const dropZoneContent  = $('dropZoneContent');
    const dropZoneSelected = $('dropZoneSelected');
    const processButton    = $('processButton');
    const processingPanel  = $('processingPanel');
    const completedPanel   = $('completedPanel');
    const errorPanel       = $('errorPanel');
    const progressBar      = $('progressBar');
    const progressPercent  = $('progressPercent');
    const progressMessage  = $('progressMessage');
    const liveResultsBody  = $('liveResultsBody');
    const clearFileBtn     = $('clearFile');

    let selectedFile = null;

    // ---------- Helpers ----------
    function showError(msg) {
        errorPanel.style.display = 'block';
        $('errorMessage').textContent = msg;
    }
    function clearError() {
        errorPanel.style.display = 'none';
        $('errorMessage').textContent = '';
    }
    function formatBytes(b) {
        if (!b) return '0 B';
        return b < 1024 ? b + ' B'
             : b < 1048576 ? (b / 1024).toFixed(1) + ' KB'
             : (b / 1048576).toFixed(1) + ' MB';
    }
    function isDocx(file) {
        return !!file && (
            /\.docx$/i.test(file.name) ||
            file.type === 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
        );
    }
    function setButtonBusy(busy, label) {
        processButton.disabled = busy;
        processButton.innerHTML = busy
            ? '<span class="btn-spinner"></span>' + (label || 'Uploading...')
            : '<i class="fa-solid fa-wand-magic-sparkles me-2"></i>Process DOIs';
    }
    function scrollTo(el) {
        if (el) el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
    function escHtml(str) {
        return String(str)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;')
            .replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }

    // ---------- File selection ----------
    function setFile(file) {
        if (!isDocx(file)) { clearFile(); showError('Only .docx files are supported.'); return; }
        clearError();
        selectedFile = file;
        $('selectedFileName').textContent = file.name;
        $('selectedFileSize').textContent = formatBytes(file.size);
        dropZoneContent.style.display  = 'none';
        dropZoneSelected.style.display = 'flex';
        try { const dt = new DataTransfer(); dt.items.add(file); fileInput.files = dt.files; } catch (_) {}
        setButtonBusy(false);
    }
    function clearFile() {
        selectedFile = null;
        try { fileInput.value = ''; } catch (_) {}
        dropZoneContent.style.display  = 'block';
        dropZoneSelected.style.display = 'none';
        $('selectedFileName').textContent = 'No file selected';
        $('selectedFileSize').textContent = '';
        processButton.disabled = false;
    }

    // ---------- Drop zone ----------
    dropZone.addEventListener('dragover',  e => { e.preventDefault(); dropZone.classList.add('drag-over'); });
    dropZone.addEventListener('dragleave', () => dropZone.classList.remove('drag-over'));
    dropZone.addEventListener('drop', e => {
        e.preventDefault(); dropZone.classList.remove('drag-over');
        const f = e.dataTransfer?.files?.[0]; if (f) setFile(f);
    });
    fileInput.addEventListener('change', () => { const f = fileInput.files?.[0]; if (f) setFile(f); });
    clearFileBtn.addEventListener('click', e => { e.stopPropagation(); e.preventDefault(); clearFile(); });
    dropZone.addEventListener('click', e => {
        if (e.target.closest('#clearFile')) return;
        if (dropZoneSelected.style.display === 'flex') return;
        fileInput.click();
    });
    dropZone.addEventListener('keydown', e => {
        if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); fileInput.click(); }
    });

    // ---------- FormData ----------
    function buildFormData() {
        const fd = new FormData(uploadForm);
        if (selectedFile && (!fileInput.files || fileInput.files.length === 0)) {
            fd.delete('file'); fd.append('file', selectedFile, selectedFile.name);
        } else if (selectedFile && fileInput.files[0] !== selectedFile) {
            fd.delete('file'); fd.append('file', selectedFile, selectedFile.name);
        }
        return fd;
    }

    // ---------- Submit ----------
    uploadForm.addEventListener('submit', async e => {
        e.preventDefault(); e.stopPropagation();
        const file = selectedFile || fileInput.files?.[0];
        if (!isDocx(file)) { showError('Please select a .docx file first.'); return; }
        clearError();
        resetUI();
        setButtonBusy(true, 'Uploading...');

        try {
            const res  = await fetch('/api/upload', {
                method: 'POST', body: buildFormData(),
                credentials: 'same-origin', headers: { Accept: 'application/json' }
            });
            const text = await res.text();
            let data = {};
            try { data = text ? JSON.parse(text) : {}; } catch (_) {}
            if (!res.ok)    throw new Error(data.error || `Upload failed (${res.status}).`);
            if (!data.jobId) throw new Error(data.error || 'Upload succeeded but no jobId returned.');

            setButtonBusy(true, 'Processing...');
            processingPanel.style.display = 'block';

            // ── Scroll to progress panel after upload ──
            scrollTo(processingPanel);

            startPolling(data.jobId);
        } catch (err) {
            console.error(err);
            showError(err.message || 'Upload failed.');
            setButtonBusy(false);
            processingPanel.style.display = 'none';
        }
    });

    // ---------- Reset ----------
    function resetUI() {
        [processingPanel, completedPanel, errorPanel].forEach(el => el.style.display = 'none');
        clearError();
        if (liveResultsBody) {
            liveResultsBody.innerHTML =
                `<tr><td colspan="3" class="text-center text-muted py-4">
                   <i class="fa-solid fa-hourglass-half me-2"></i>Processing references...
                 </td></tr>`;
        }
        const rc = $('resultCount'); if (rc) rc.textContent = '0';
        if (progressBar) {
            progressBar.style.width = '0%';
            progressBar.className   = 'progress-bar progress-bar-striped progress-bar-animated bg-primary';
            progressBar.setAttribute('aria-valuenow', '0');
        }
        if (progressPercent) progressPercent.textContent = '0%';
        if (progressMessage) progressMessage.textContent = 'Starting processing...';
        ['statTotal', 'statProcessed', 'statFailed'].forEach(id => {
            const el = $(id); if (el) el.textContent = '0';
        });
    }

    // ---------- Process Another ----------
    $('processAnotherBtn')?.addEventListener('click', () => {
        resetUI(); clearFile(); selectedFile = null;
        const dl = $('downloadLink'); if (dl) dl.href = '#';
        const cm = $('completedMessage'); if (cm) cm.textContent = '';
        window.scrollTo({ top: 0, behavior: 'smooth' });
    });

    $('retryBtn')?.addEventListener('click', () => uploadForm.requestSubmit());

    // ---------- Polling ----------
    function startPolling(jobId) {
        if (typeof window.pollJobProgress !== 'function') {
            showError('Progress module not loaded.'); setButtonBusy(false); return;
        }
        window.pollJobProgress(jobId, {
            onProgress(p, pct) {
                $('statTotal').textContent     = p.total     ?? 0;
                $('statProcessed').textContent = p.processed ?? 0;
                $('statFailed').textContent    = p.failed    ?? 0;
                progressBar.style.width = pct + '%';
                progressBar.setAttribute('aria-valuenow', pct);
                progressPercent.textContent = pct + '%';
                progressMessage.textContent =
                    `Processed ${p.processed} of ${p.total}${p.failed > 0 ? ` — ${p.failed} failed` : ''}`;
            },
            onComplete(p, safeId) {
                progressBar.style.width     = '100%';
                progressBar.className       = 'progress-bar bg-success';
                progressBar.setAttribute('aria-valuenow', '100');
                progressPercent.textContent = '100%';
                progressMessage.textContent = 'Processing complete!';

                completedPanel.style.display = 'block';
                $('completedMessage').textContent =
                    `${p.processed} of ${p.total} references processed${p.failed > 0 ? `, ${p.failed} could not find DOI` : ' successfully'}.`;
                $('downloadLink').href = `/api/download/${encodeURIComponent(safeId || jobId)}`;

                setButtonBusy(false);

                // Fetch and render the references table
                fetch(`/api/jobs/${encodeURIComponent(safeId || jobId)}/references`)
                    .then(r => r.json())
                    .then(refs => {
                        const tbody    = $('liveResultsBody');
                        const card     = $('resultsCard');
                        const countEl  = $('resultCount');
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
                                <td class="text-break small">${escHtml(r.text)}</td>
                                <td class="small">${doiHtml}</td>
                                <td>${badge}</td>
                            </tr>`;
                        }).join('');

                        // Scroll to results table
                        scrollTo(card);
                    })
                    .catch(() => {});

                // Scroll to download button
                scrollTo(completedPanel);
            },
            onError(msg) { showError(msg); setButtonBusy(false); }
        });
    }

    clearFile();
})();
