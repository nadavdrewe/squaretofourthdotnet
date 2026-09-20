document.querySelectorAll('[data-print]').forEach(button => button.addEventListener('click', () => window.print()));
document.querySelectorAll('[data-password-toggle]').forEach(button => button.addEventListener('click', () => {
    const input = document.getElementById(button.dataset.passwordToggle);
    if (!input) return;
    const reveal = input.type === 'password';
    input.type = reveal ? 'text' : 'password';
    button.textContent = reveal ? 'Hide' : 'Show';
    button.setAttribute('aria-label', `${reveal ? 'Hide' : 'Show'} ${input.id === 'code' ? 'private resume code' : 'password'}`);
}));
document.querySelectorAll('[data-access-code]').forEach(input => input.addEventListener('input', () => {
    input.value = input.value.replace(/[^a-z]/gi, '').toUpperCase().slice(0, 6);
}));
document.querySelectorAll('[data-copy-target]').forEach(button => button.addEventListener('click', async () => {
    const source = document.getElementById(button.dataset.copyTarget);
    const status = document.querySelector('[data-copy-status]');
    if (!source) return;
    try {
        const value = source.textContent.trim();
        let copied = false;
        if (navigator.clipboard && window.isSecureContext) {
            try {
                await navigator.clipboard.writeText(value);
                copied = true;
            } catch {
                // Fall back for browsers that expose the API but deny it at runtime.
            }
        }
        if (!copied) {
            const temporary = document.createElement('textarea');
            temporary.value = value;
            temporary.setAttribute('readonly', '');
            temporary.style.position = 'fixed';
            temporary.style.opacity = '0';
            document.body.appendChild(temporary);
            temporary.select();
            if (!document.execCommand('copy')) throw new Error('Copy command was rejected.');
            temporary.remove();
        }
        button.textContent = 'Copied';
        const label = source.id === 'private-access-code' ? 'Private resume code' : source.id === 'generated-access-code' ? 'Access code' : 'Project reference';
        if (status) status.textContent = `${label} copied.`;
        window.setTimeout(() => { button.textContent = 'Copy'; }, 1800);
    } catch {
        if (status) status.textContent = 'Copy was blocked by the browser. Select the value manually.';
    }
}));
document.querySelectorAll('[data-download-access]').forEach(button => button.addEventListener('click', () => {
    const reference = document.getElementById('project-reference')?.textContent.trim();
    const code = document.getElementById('private-access-code')?.textContent.trim();
    if (!reference || !code) return;
    const content = [
        'Square to SAP requirements workspace',
        `Company: ${button.dataset.company || ''}`,
        `Project reference: ${reference}`,
        `Private resume code: ${code}`,
        `Resume at: ${window.location.origin}/sap/requirements`,
        '',
        'Keep both values private. Together they allow access to all saved answers and exports.'
    ].join('\r\n');
    const url = URL.createObjectURL(new Blob([content], { type: 'text/plain;charset=utf-8' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = `square-sap-access-${reference.slice(0, 8)}.txt`;
    link.click();
    URL.revokeObjectURL(url);
}));

const adminSearch = document.querySelector('[data-admin-search]');
const adminStatus = document.querySelector('[data-admin-status]');
if (adminSearch && adminStatus) {
    const rows = [...document.querySelectorAll('[data-admin-row]')];
    const noResults = document.querySelector('[data-admin-no-results]');
    const count = document.querySelector('[data-admin-count]');
    function filterAdminRows() {
        const query = adminSearch.value.trim().toLocaleLowerCase();
        const status = adminStatus.value;
        let visible = 0;
        rows.forEach(row => {
            const show = (!query || row.textContent.toLocaleLowerCase().includes(query)) && (!status || row.dataset.status === status);
            row.hidden = !show;
            if (show) visible++;
        });
        if (noResults) noResults.hidden = visible !== 0;
        if (count) count.textContent = `Showing ${visible} of ${rows.length} workspace${rows.length === 1 ? '' : 's'}`;
    }
    adminSearch.addEventListener('input', filterAdminRows);
    adminStatus.addEventListener('change', filterAdminRows);
}
const form = document.querySelector('[data-discovery-form]');
if (form) {
    let dirty = false;
    const conditionals = [...form.querySelectorAll('[data-when]')];
    const stickyActions = form.querySelector('.sticky-actions');
    const dirtyStatus = form.querySelector('[data-dirty]');
    const saveDraft = form.querySelector('[data-save-draft]');
    const currentSection = document.querySelector('[data-current-section="true"]');

    function isAnswered(question) {
        const control = question.querySelector('input:not([type="hidden"]),select,textarea');
        return control && !control.disabled && control.value.trim().length > 0;
    }

    function updateProgress() {
        let sectionRequired = 0;
        let sectionAnswered = 0;
        form.querySelectorAll('[data-question-group]').forEach(group => {
            const questions = [...group.querySelectorAll('.question:not([hidden])')];
            const required = questions.filter(question => question.dataset.required === 'true');
            const answered = required.filter(isAnswered).length;
            const progress = group.querySelector('[data-group-progress]');
            if (progress) progress.textContent = `${answered} / ${required.length} required`;
            group.classList.toggle('is-complete', required.length > 0 && answered === required.length);
            group.hidden = questions.length === 0;
            sectionRequired += required.length;
            sectionAnswered += answered;
        });
        const progress = form.previousElementSibling?.querySelector?.('[data-section-progress]') || document.querySelector('[data-section-progress]');
        const progressText = form.previousElementSibling?.querySelector?.('[data-section-progress-text]') || document.querySelector('[data-section-progress-text]');
        if (progress) {
            progress.max = Math.max(sectionRequired, 1);
            progress.value = sectionAnswered;
        }
        if (progressText) progressText.textContent = `${sectionAnswered} / ${sectionRequired}`;
        const currentSectionProgress = currentSection?.querySelector('.step-copy small');
        if (currentSectionProgress) currentSectionProgress.textContent = `${sectionAnswered} / ${sectionRequired} ready`;
        currentSection?.classList.toggle('complete', sectionRequired > 0 && sectionAnswered === sectionRequired);
    }

    function updateConditions() {
        conditionals.forEach(section => {
            const dependency = section.dataset.when;
            if (!dependency) return;
            const input = document.getElementById(dependency);
            // Dependencies on earlier sections are resolved by the server.
            if (input) {
                const dependencyQuestion = input.closest('.question');
                const dependencyUnavailable = input.disabled || dependencyQuestion?.hidden;
                section.hidden = dependencyUnavailable || !input.value || (section.dataset.notEquals === 'true' ? input.value === section.dataset.equals : input.value !== section.dataset.equals);
            }
            section.querySelectorAll('input,select,textarea').forEach(control => control.disabled = section.hidden);
        });
        updateProgress();
    }
    form.addEventListener('input', event => {
        dirty = true;
        if (dirtyStatus) dirtyStatus.textContent = 'Unsaved changes';
        stickyActions?.classList.add('is-dirty');
        if (event.target instanceof HTMLTextAreaElement) {
            event.target.style.height = 'auto';
            event.target.style.height = `${Math.min(event.target.scrollHeight, 320)}px`;
        }
        updateConditions();
    });
    form.addEventListener('submit', event => {
        dirty = false;
        form.classList.add('is-submitting');
        const destination = event.submitter?.dataset.navigateLabel;
        if (dirtyStatus) dirtyStatus.textContent = destination ? `Saving and opening ${destination}...` : 'Saving...';
    });
    document.addEventListener('keydown', event => {
        if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
            event.preventDefault();
            if (saveDraft && form.reportValidity()) form.requestSubmit(saveDraft);
        }
    });
    window.addEventListener('beforeunload', event => { if (dirty) { event.preventDefault(); event.returnValue = ''; } });
    form.querySelectorAll('textarea').forEach(textarea => {
        if (textarea.value) {
            textarea.style.height = 'auto';
            textarea.style.height = `${Math.min(textarea.scrollHeight, 320)}px`;
        }
    });
    updateConditions();
}

const assistant = document.querySelector('[data-sap-assistant]');
if (assistant) {
    const assistantForm = assistant.querySelector('[data-assistant-form]');
    const question = assistant.querySelector('#assistant-question');
    const feed = assistant.querySelector('[data-assistant-feed]');
    const status = assistant.querySelector('[data-assistant-status]');
    const submit = assistantForm.querySelector('button[type="submit"]');
    const cancel = assistant.querySelector('[data-assistant-cancel]');
    const clearChat = assistant.querySelector('[data-assistant-clear]');
    const questionCount = assistant.querySelector('[data-assistant-count]');
    const pulse = assistant.querySelector('[data-assistant-pulse]');
    const nextMissing = assistant.querySelector('[data-assistant-next-missing]');
    const initialFeed = feed.innerHTML;
    const promptButtons = [...assistant.querySelectorAll('[data-assistant-prompt]')];
    const fieldButtons = [...document.querySelectorAll('[data-assistant-field]')];
    const assistedFields = new Set();
    const appliedValues = new Map();
    const history = [];
    let activeRequest = null;
    let applyingSuggestion = false;

    function addMessage(kind, title, text) {
        const message = document.createElement('div');
        message.className = `assistant-message ${kind}`;
        const strong = document.createElement('strong');
        strong.textContent = title;
        const body = document.createElement('p');
        body.textContent = text;
        message.append(strong, body);
        feed.appendChild(message);
        message.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        return message;
    }

    function currentAnswers() {
        const values = {};
        document.querySelectorAll('[name^="answers["]:not(:disabled)').forEach(control => {
            const match = control.name.match(/^answers\[(.+)]$/);
            if (match) values[match[1]] = control.value;
        });
        return values;
    }

    function syncAssistedFields() {
        const target = document.querySelector('[data-assistant-fields]');
        if (target) target.value = [...assistedFields].sort().join(',');
    }

    function setBusy(busy) {
        submit.disabled = busy;
        promptButtons.forEach(button => { button.disabled = busy; });
        fieldButtons.forEach(button => { button.disabled = busy; });
        if (clearChat) clearChat.disabled = busy;
        if (nextMissing) nextMissing.disabled = busy || nextMissing.dataset.complete === 'true';
        cancel.hidden = !busy;
        assistant.setAttribute('aria-busy', busy ? 'true' : 'false');
    }

    function updatePulse() {
        if (!pulse || !form) return;
        const required = [...form.querySelectorAll('.question:not([hidden])[data-required="true"]')];
        const unanswered = required.filter(item => {
            const control = item.querySelector('input:not([type="hidden"]),select,textarea');
            return !control || control.disabled || control.value.trim().length === 0;
        });
        const answered = required.length - unanswered.length;
        const remaining = unanswered.length;
        const answeredTarget = pulse.querySelector('[data-pulse-answered]');
        const note = pulse.querySelector('[data-pulse-note]');
        if (answeredTarget) answeredTarget.textContent = answered;
        if (note) note.textContent = remaining === 0 ? 'Ready for a consistency review.' : `${remaining} decision${remaining === 1 ? '' : 's'} still need an answer.`;
        pulse.classList.toggle('complete', remaining === 0);
        if (nextMissing) {
            const label = nextMissing.querySelector('[data-assistant-next-label]');
            const nextLabel = unanswered[0]?.querySelector('label')?.childNodes[0]?.textContent?.trim();
            nextMissing.dataset.complete = remaining === 0 ? 'true' : 'false';
            nextMissing.querySelector('span').textContent = remaining === 0 ? 'Section complete' : 'Next unanswered';
            if (label) label.textContent = nextLabel || 'All required decisions are answered';
            nextMissing.disabled = remaining === 0 || activeRequest !== null;
        }
    }

    function addFindings(findings, container) {
        if (!findings?.length) return;
        const list = document.createElement('div');
        list.className = 'assistant-findings';
        findings.forEach(finding => {
            const item = document.createElement('div');
            item.className = `assistant-finding ${finding.kind || 'missing'}`;
            const kind = document.createElement('strong');
            kind.textContent = finding.kind || 'note';
            const text = document.createElement('span');
            text.textContent = finding.text;
            item.append(kind, text);
            const target = finding.fieldId ? document.getElementById(finding.fieldId) : null;
            if (target) {
                const open = document.createElement('button');
                open.type = 'button';
                open.className = 'assistant-finding-target';
                open.textContent = 'Open question';
                open.addEventListener('click', () => {
                    const questionBlock = target.closest('.question');
                    questionBlock?.scrollIntoView({ behavior: 'smooth', block: 'center' });
                    questionBlock?.classList.add('assistant-highlight');
                    window.setTimeout(() => questionBlock?.classList.remove('assistant-highlight'), 2200);
                    target.focus({ preventScroll: true });
                });
                item.appendChild(open);
            }
            list.appendChild(item);
        });
        container.appendChild(list);
    }

    function addSuggestion(suggestion, container) {
        const card = document.createElement('div');
        card.className = 'assistant-suggestion';
        const label = document.querySelector(`label[for="${CSS.escape(suggestion.fieldId)}"]`)?.textContent?.replace('*', '').trim() || suggestion.fieldId;
        const heading = document.createElement('strong');
        heading.textContent = label;
        const value = document.createElement('p');
        value.textContent = suggestion.suggestedValue;
        const target = document.getElementById(suggestion.fieldId);
        if (!target) return;
        if (target.value && target.value !== suggestion.suggestedValue) {
            const existing = document.createElement('p');
            existing.className = 'assistant-existing';
            existing.textContent = `Current answer: ${target.value}`;
            card.appendChild(existing);
        }
        const rationale = document.createElement('small');
        rationale.textContent = suggestion.rationale;
        const use = document.createElement('button');
        use.type = 'button';
        use.className = 'assistant-apply';
        use.textContent = 'Use this draft';
        let replacementConfirmed = false;
        use.addEventListener('click', () => {
            if (target.value && target.value !== suggestion.suggestedValue && !replacementConfirmed) {
                replacementConfirmed = true;
                use.textContent = 'Confirm replace';
                use.classList.add('confirm');
                return;
            }
            const previousValue = target.value;
            applyingSuggestion = true;
            target.value = suggestion.suggestedValue;
            target.dispatchEvent(new Event('input', { bubbles: true }));
            target.dispatchEvent(new Event('change', { bubbles: true }));
            applyingSuggestion = false;
            assistedFields.add(suggestion.fieldId);
            appliedValues.set(suggestion.fieldId, suggestion.suggestedValue);
            syncAssistedFields();
            use.textContent = 'Added - save the form';
            use.disabled = true;
            const undo = document.createElement('button');
            undo.type = 'button';
            undo.className = 'assistant-undo';
            undo.textContent = 'Undo';
            undo.addEventListener('click', () => {
                if (target.value !== suggestion.suggestedValue) {
                    status.textContent = 'This answer changed after the draft was applied, so it was not overwritten.';
                    return;
                }
                applyingSuggestion = true;
                target.value = previousValue;
                target.dispatchEvent(new Event('input', { bubbles: true }));
                target.dispatchEvent(new Event('change', { bubbles: true }));
                applyingSuggestion = false;
                assistedFields.delete(suggestion.fieldId);
                appliedValues.delete(suggestion.fieldId);
                syncAssistedFields();
                replacementConfirmed = false;
                use.textContent = previousValue ? 'Replace with this draft' : 'Use this draft';
                use.classList.remove('confirm');
                use.disabled = false;
                undo.remove();
                status.textContent = 'Draft removed. Nothing has been saved.';
                target.focus();
            });
            card.appendChild(undo);
            target.focus();
        });
        card.append(heading, value, rationale, use);
        container.appendChild(card);
    }

    async function ask(prompt, mode = 'ask', fieldId = '') {
        prompt = (prompt || '').trim();
        if (prompt.length < 2 || activeRequest) { question.focus(); return; }
        const priorHistory = history.slice(-6);
        const title = fieldId ? `Help with ${document.querySelector(`[data-assistant-field="${CSS.escape(fieldId)}"]`)?.dataset.assistantLabel || fieldId}` : 'You';
        addMessage('user', title, prompt);
        history.push({ role: 'user', text: prompt });
        status.textContent = 'Thinking through this section...';
        activeRequest = new AbortController();
        setBusy(true);
        try {
            const token = assistantForm.querySelector('[name="__RequestVerificationToken"]').value;
            const response = await fetch(assistant.dataset.endpoint, {
                method: 'POST',
                credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token },
                signal: activeRequest.signal,
                body: JSON.stringify({ message: prompt, mode, fieldId, draftAnswers: currentAnswers(), history: priorHistory })
            });
            const data = await response.json().catch(() => ({}));
            if (!response.ok) throw new Error(data.error || (response.status === 429 ? 'The guide is busy. Please wait a moment and try again.' : 'The guide could not answer just now.'));
            const message = addMessage('guide', data.isFallback ? 'Built-in form guide' : 'AI assistant', data.answer || 'I need a little more detail to help with that.');
            history.push({ role: 'assistant', text: data.answer || '' });
            addFindings(data.findings, message);
            (data.warnings || []).forEach(warning => {
                const note = document.createElement('p');
                note.className = 'assistant-warning';
                note.textContent = warning;
                message.appendChild(note);
            });
            if (data.nextAction) {
                const next = document.createElement('div');
                next.className = 'assistant-next-action';
                const heading = document.createElement('strong');
                heading.textContent = 'Next best action';
                const action = document.createElement('p');
                action.textContent = data.nextAction;
                next.append(heading, action);
                message.appendChild(next);
            }
            if ((data.followUpQuestions || []).length) {
                const followups = document.createElement('div');
                followups.className = 'assistant-followups';
                data.followUpQuestions.forEach(item => {
                    const button = document.createElement('button');
                    button.type = 'button';
                    button.textContent = item;
                    button.addEventListener('click', () => {
                        question.value = item;
                        question.dispatchEvent(new Event('input', { bubbles: true }));
                        status.textContent = 'Follow-up ready. Edit it or press Ctrl + Enter to ask.';
                        question.focus();
                    });
                    followups.appendChild(button);
                });
                message.appendChild(followups);
            }
            (data.suggestions || []).forEach(item => addSuggestion(item, message));
            question.value = '';
            question.dispatchEvent(new Event('input', { bubbles: true }));
            status.textContent = 'Nothing was saved or submitted.';
        } catch (error) {
            if (error.name === 'AbortError') {
                if (history.at(-1)?.role === 'user' && history.at(-1)?.text === prompt) history.pop();
                status.textContent = 'Request cancelled. Your form has not been changed.';
            } else {
                addMessage('error', 'AI assistant unavailable', error.message);
                status.textContent = 'Your form has not been changed.';
            }
        } finally {
            activeRequest = null;
            setBusy(false);
        }
    }

    assistantForm.addEventListener('submit', event => { event.preventDefault(); ask(question.value); });
    clearChat?.addEventListener('click', () => {
        history.splice(0);
        feed.innerHTML = initialFeed;
        question.value = '';
        question.dispatchEvent(new Event('input', { bubbles: true }));
        status.textContent = 'Conversation cleared. Form answers were not changed.';
        question.focus();
    });
    nextMissing?.addEventListener('click', () => {
        const targetQuestion = [...form.querySelectorAll('.question:not([hidden])[data-required="true"]')].find(item => {
            const control = item.querySelector('input:not([type="hidden"]),select,textarea');
            return control && !control.disabled && control.value.trim().length === 0;
        });
        const control = targetQuestion?.querySelector('input:not([type="hidden"]),select,textarea');
        if (!targetQuestion || !control) return;
        targetQuestion.scrollIntoView({ behavior: 'smooth', block: 'center' });
        targetQuestion.classList.add('assistant-highlight');
        window.setTimeout(() => targetQuestion.classList.remove('assistant-highlight'), 2200);
        control.focus({ preventScroll: true });
        status.textContent = 'Next required decision opened. Nothing has been changed.';
    });
    question.addEventListener('input', () => {
        if (questionCount) questionCount.textContent = `${question.value.length.toLocaleString()} / 1,500`;
    });
    question.addEventListener('keydown', event => {
        if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
            event.preventDefault();
            assistantForm.requestSubmit();
        }
    });
    cancel.addEventListener('click', () => activeRequest?.abort());
    promptButtons.forEach(button => button.addEventListener('click', () => ask(button.dataset.assistantPrompt, button.dataset.assistantMode || 'ask')));
    fieldButtons.forEach(button => button.addEventListener('click', () => {
        assistant.scrollIntoView({ behavior: 'smooth', block: 'start' });
        ask(`Explain what this question needs, identify any missing facts, and draft an answer only if my existing requirements support it.`, 'field', button.dataset.assistantField);
    }));
    form?.addEventListener('input', event => {
        const fieldId = event.target?.id;
        if (!applyingSuggestion && fieldId && appliedValues.has(fieldId) && event.target.value !== appliedValues.get(fieldId)) {
            appliedValues.delete(fieldId);
            assistedFields.delete(fieldId);
            syncAssistedFields();
        }
        updatePulse();
    });
    updatePulse();
}
