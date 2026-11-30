import { useEffect, useId, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import Banner, { Card, FormField, LiveStatus, OutlinedButton } from '../shared/ui';
import { reportingModeLabel } from './Receipt';
import { accessFailure, EmployeeApiError, employeeRoutes, loadPolicy, submitCase } from './employeeApi';
import type { AccessFailure, Condition, EmployeeCase, IntakePolicy, Question, Submission } from './employeeApi';

type Answers = Record<string, string>;
type Errors = Record<string, string>;

function matches(condition: Condition, answers: Answers) {
  return Object.hasOwn(answers, condition.questionId)
    && answers[condition.questionId] === condition.equalsAnswer;
}

function branch(questions: Question[], draft: Answers) {
  const answers: Answers = Object.create(null);
  const visible = questions.filter((question) => {
    if (question.when && !matches(question.when, answers)) return false;
    if (Object.hasOwn(draft, question.id)) answers[question.id] = draft[question.id];
    return true;
  });
  return { visible, answers };
}

function validate(mode: string, categoryId: string, questions: Question[], answers: Answers) {
  const errors: Errors = {};
  if (!mode) errors.mode = 'Choose a reporting mode.';
  if (!categoryId) errors.categoryId = 'Choose a category.';
  questions.forEach((question) => {
    const value = answers[question.id] ?? '';
    if (!value.trim() && question.required) {
      errors[`answers.${question.id}`] = 'This field is required.';
    } else if (value.length > question.maximumLength || value.includes('\0')
      || (value && question.choices?.length && !question.choices.includes(value))) {
      errors[`answers.${question.id}`] = 'Enter a permitted answer.';
    }
  });
  return errors;
}

export default function Intake({ initialPolicy, onCommitted, onAccessFailure }: {
  initialPolicy: IntakePolicy;
  onCommitted: (receipt: EmployeeCase, policy: IntakePolicy) => void;
  onAccessFailure: (failure: AccessFailure) => void;
}) {
  const [policy, setPolicy] = useState(initialPolicy);
  const [mode, setMode] = useState('');
  const [categoryId, setCategoryId] = useState('');
  const [draft, setDraft] = useState<Answers>({});
  const [errors, setErrors] = useState<Errors>({});
  const [focusRequest, setFocusRequest] = useState<{ field: string }>();
  const [message, setMessage] = useState('');
  const [pending, setPending] = useState(false);
  const [retry, setRetry] = useState<Submission>();
  const [review, setReview] = useState(false);
  const [conflict, setConflict] = useState(false);
  const form = useRef<HTMLFormElement>(null);
  const inFlight = useRef<AbortController | null>(null);
  const modeHint = useId();
  const modeError = useId();
  const questions = policy.categories.find(({ id }) => id === categoryId)?.questions ?? [];
  const { visible, answers } = branch(questions, draft);
  const guidance = policy.guidanceRules?.filter((rule) => rule.categoryId === categoryId
    && matches(rule.when, answers));
  const urgent = !policy.guidanceRules || guidance?.some(({ kind }) => kind === 'urgent');
  const conflictGuidance = guidance?.some(({ kind }) => kind === 'conflict');

  useEffect(() => () => inFlight.current?.abort(), []);

  useEffect(() => {
    if (!focusRequest) return;
    const control = form.current?.elements.namedItem(focusRequest.field);
    if (control instanceof RadioNodeList) {
      const firstRadio = control.item(0);
      if (firstRadio instanceof HTMLElement) firstRadio.focus();
    } else if (control instanceof HTMLElement) control.focus();
  }, [focusRequest]);

  function clearErrors(field: string, applicable: Question[]) {
    const names = new Set(['mode', 'categoryId', ...applicable.map(({ id }) => `answers.${id}`)]);
    setErrors((previous) => Object.fromEntries(Object.entries(previous)
      .filter(([name]) => name !== field && names.has(name))));
    setMessage('');
  }

  function showErrors(fieldErrors: Errors, fallback: string) {
    setErrors(fieldErrors);
    const first = ['mode', 'categoryId', ...visible.map(({ id }) => `answers.${id}`)]
      .find((field) => Object.hasOwn(fieldErrors, field));
    setMessage(first ? 'Check the highlighted fields before submitting.' : fallback);
    if (first) setFocusRequest({ field: first });
  }

  async function refreshPolicy() {
    if (inFlight.current) return;
    const request = new AbortController();
    inFlight.current = request;
    setPending(true);
    try {
      const current = await loadPolicy(request.signal);
      if (request.signal.aborted) return;
      const category = current.categories.find(({ id }) => id === categoryId);
      const compatible = Object.fromEntries((category?.questions ?? []).filter((question) => {
        const value = answers[question.id];
        return value !== undefined && value.length <= question.maximumLength
          && (!question.choices?.length || question.choices.includes(value));
      }).map(({ id }) => [id, answers[id]]));
      setPolicy(current);
      setMode(current.modes.some(({ id }) => id === mode) ? mode : '');
      setCategoryId(category?.id ?? '');
      setDraft(branch(category?.questions ?? [], compatible).answers);
      setReview(false);
      setMessage('Review the updated form and guidance before submitting.');
    } catch (error) {
      if (request.signal.aborted) return;
      const failure = accessFailure(error);
      if (failure) onAccessFailure(failure);
      else setMessage('Could not load the updated form. Try again.');
    } finally {
      if (!request.signal.aborted) {
        inFlight.current = null;
        setPending(false);
      }
    }
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || review || conflict) return;

    if (!retry) {
      const fieldErrors = validate(mode, categoryId, visible, answers);
      if (Object.keys(fieldErrors).length) {
        showErrors(fieldErrors, 'Check the form before submitting.');
        return;
      }
    }

    const submission = retry ?? {
      policyVersion: policy.policyVersion, mode, categoryId,
      answers: Object.fromEntries(Object.entries(answers).filter(([, value]) => value.trim())),
      retryToken: globalThis.crypto.randomUUID(),
    };
    const request = new AbortController();
    inFlight.current = request;
    setPending(true);
    setMessage('');
    try {
      const receipt = await submitCase(submission, request.signal);
      if (!request.signal.aborted) onCommitted(receipt, policy);
    } catch (error) {
      if (request.signal.aborted) return;
      const failure = accessFailure(error);
      if (failure) {
        onAccessFailure(failure);
      } else if (error instanceof EmployeeApiError && error.code === 'validation_failed') {
        setRetry(undefined);
        const fields = Object.fromEntries(Object.entries(error.fields ?? {}).map(([field, codes]) => [
          field, Array.isArray(codes) && codes.includes('required')
            ? 'This field is required.' : 'Enter a permitted value.',
        ]));
        showErrors(fields, 'The submission was not accepted. Review the form and try again.');
      } else if (error instanceof EmployeeApiError && error.code === 'policy_review_required') {
        setRetry(undefined);
        setReview(true);
        setMessage('The form has changed. Load the current form and review it before submitting.');
      } else if (error instanceof EmployeeApiError && error.code === 'retry_conflict') {
        setConflict(true);
        setMessage('This submission could not be confirmed. Check My grievances before starting again.');
      } else {
        setRetry(submission);
        setMessage('Submission is not confirmed. Retry the same submission to avoid creating a duplicate.');
      }
    } finally {
      if (!request.signal.aborted) {
        inFlight.current = null;
        setPending(false);
      }
    }
  }

  const locked = pending || !!retry || review || conflict;
  return (
    <div className="employee-stack">
      <div className="workspace-hero">
        <h1>Submit a grievance</h1>
        <p>Choose how to report and tell us what happened.</p>
      </div>
      <div className="content-grid employee-intake">
        <form ref={form} onSubmit={submit} noValidate className="border-card employee-stack">
          <fieldset className="employee-stack" disabled={locked}>
            <legend>1. Choose your reporting mode</legend>
            <div className="form-grid">
              {policy.modes.map((option) => (
                <label className="border-card employee-mode" key={option.id}>
                  <input
                    type="radio" name="mode" value={option.id} checked={mode === option.id} required
                    aria-invalid={errors.mode ? true : undefined}
                    aria-describedby={errors.mode ? `${modeHint} ${modeError}` : modeHint}
                    onChange={() => { setMode(option.id); clearErrors('mode', visible); }}
                  />
                  <span><strong>{reportingModeLabel(option)}</strong><br />{option.disclosure}</span>
                </label>
              ))}
            </div>
            {errors.mode && <p className="form-error" id={modeError}>Error: {errors.mode}</p>}
            <div id={modeHint}>
              <Banner title="What anonymity means here">
                Your company identity provider may record sign-in. Details you include can identify you,
                even if you choose to report anonymously to case staff.
              </Banner>
            </div>
          </fieldset>
          <fieldset className="employee-stack" disabled={locked}>
            <legend>2. Tell us what happened</legend>
            <FormField label="Category (required)" error={errors.categoryId}>
              {(controlProps) => (
                <select {...controlProps} name="categoryId" value={categoryId} required
                  onChange={(event) => {
                    setCategoryId(event.target.value);
                    setDraft({});
                    clearErrors('categoryId', []);
                  }}>
                  <option value="">Select a category</option>
                  {policy.categories.map(({ id, label }) => <option key={id} value={id}>{label}</option>)}
                </select>
              )}
            </FormField>
            {visible.map((question) => {
              const { id, prompt, required, choices, maximumLength } = question;
              const name = `answers.${id}`;
              return (
                <FormField key={`${categoryId}:${id}`} label={required ? `${prompt} (required)` : prompt}
                  error={errors[name]}>
                  {(controlProps) => {
                    const props = {
                      ...controlProps, name, required, value: answers[id] ?? '',
                      onChange(event: React.ChangeEvent<HTMLSelectElement | HTMLTextAreaElement>) {
                        const next = branch(questions, { ...draft, [id]: event.target.value });
                        setDraft(next.answers);
                        clearErrors(name, next.visible);
                      },
                    };
                    return choices?.length ? (
                      <select {...props}>
                        <option value="">Choose an answer</option>
                        {choices.map((choice) => <option key={choice} value={choice}>{choice}</option>)}
                      </select>
                    ) : <textarea {...props} rows={4} maxLength={maximumLength} />;
                  }}
                </FormField>
              );
            })}
          </fieldset>
          <section className="employee-stack">
            <h2>3. Review and submit</h2>
            <div aria-live="polite" aria-atomic="true">
              {urgent && (
                <Banner title="Need urgent help?">
                  <p>Submitting a grievance is not an emergency response. Use the approved urgent channels:</p>
                  <ul>{policy.urgentChannels.map((channel) => <li key={channel}>{channel}</li>)}</ul>
                </Banner>
              )}
              {conflictGuidance && (
                <Banner title="Independent handling">
                  Your answers indicate a potential conflict with the usual case team.
                </Banner>
              )}
            </div>
            <p>Cases identified as conflicted at intake go to the designated independent team, not the usual case team.</p>
            <LiveStatus>{pending ? (review ? 'Loading the current form…' : 'Submitting…') : message}</LiveStatus>
            <div className="employee-actions">
              {review ? (
                <OutlinedButton disabled={pending} onClick={refreshPolicy}>Load current form</OutlinedButton>
              ) : (
                <OutlinedButton type="submit" disabled={pending || conflict}>
                  {retry ? 'Retry submission' : 'Submit grievance'}
                </OutlinedButton>
              )}
              <a href={employeeRoutes.grievances}>Back to my grievances</a>
            </div>
          </section>
        </form>
        <aside>
          <Card className="employee-stack">
            <h2>Your privacy</h2>
            {policy.notices.map((notice) => <p key={notice}>{notice}</p>)}
          </Card>
        </aside>
      </div>
    </div>
  );
}
