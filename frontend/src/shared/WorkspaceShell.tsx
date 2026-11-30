import { useEffect, useId, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { LiveStatus, OutlinedButton, StatusChip } from './ui';

type WorkspaceShellProps = {
  navigation: readonly { href: string; label: string }[];
  activeHref?: string;
  pageKey: string;
  onSignOut?: () => Promise<void>;
  children: ReactNode;
};

export default function WorkspaceShell({
  navigation,
  activeHref,
  pageKey,
  onSignOut,
  children,
}: WorkspaceShellProps) {
  const [darkTheme, setDarkTheme] = useState(false);
  const [signOutState, setSignOutState] = useState<'idle' | 'pending' | 'error'>('idle');
  const mainId = useId();
  const main = useRef<HTMLElement>(null);
  const previousPage = useRef(pageKey);

  useEffect(() => {
    if (previousPage.current !== pageKey) {
      previousPage.current = pageKey;
      main.current?.focus();
    }
  }, [pageKey]);

  async function signOut() {
    if (!onSignOut || signOutState === 'pending') {
      return;
    }

    setSignOutState('pending');
    try {
      await onSignOut();
      setSignOutState('idle');
    } catch {
      setSignOutState('error');
    }
  }

  return (
    <div className="workspace" data-theme={darkTheme ? 'dark' : 'light'}>
      <a
        className="skip-link"
        href={`#${mainId}`}
        onClick={(event) => {
          event.preventDefault();
          main.current?.focus();
        }}
      >
        Skip to main content
      </a>
      <header className="workspace-header">
        <div className="workspace-width workspace-masthead">
          <div className="workspace-brand">
            <svg
              aria-hidden="true"
              className="workspace-shield"
              viewBox="0 0 32 32"
              fill="none"
              stroke="currentColor"
              strokeWidth="1.6"
              strokeLinecap="round"
              strokeLinejoin="round"
            >
              <path d="M16 3 26 7v8c0 6-4 10-10 14C10 25 6 21 6 15V7l10-4Z" />
              <path d="m11.5 15.5 3 3 6-6" />
            </svg>
            <div>
              <div className="workspace-name">Workplace Grievances</div>
              <div className="workspace-subtitle">Employee relations</div>
            </div>
          </div>
          <div className="workspace-actions">
            <OutlinedButton
              aria-pressed={darkTheme}
              onClick={() => setDarkTheme((currentTheme) => !currentTheme)}
            >
              Dark theme
            </OutlinedButton>
            {onSignOut && (
              <OutlinedButton
                aria-disabled={signOutState === 'pending'}
                onClick={signOut}
              >
                Sign out
              </OutlinedButton>
            )}
          </div>
        </div>
        <div className="workspace-nav-row">
          <div className="workspace-width workspace-nav-content">
            <nav aria-label="Workspace">
              <ul className="workspace-nav-list">
                {navigation.map(({ href, label }) => (
                  <li key={href}>
                    <a
                      href={href}
                      aria-current={href === activeHref ? 'page' : undefined}
                      onClick={(event) => {
                        if (href === pageKey && !event.altKey && !event.ctrlKey
                          && !event.metaKey && !event.shiftKey) {
                          event.preventDefault();
                          main.current?.focus();
                        }
                      }}
                    >
                      {label}
                    </a>
                  </li>
                ))}
              </ul>
            </nav>
            <StatusChip>Pilot</StatusChip>
          </div>
        </div>
      </header>
      <main className="workspace-width workspace-main" id={mainId} ref={main} tabIndex={-1}>
        {onSignOut && (
          <LiveStatus>
            {signOutState === 'pending' && 'Signing out…'}
            {signOutState === 'error' && 'Could not sign out. Try again.'}
          </LiveStatus>
        )}
        {children}
      </main>
      <footer className="workspace-footer">
        <div className="workspace-width">This is not an emergency response channel.</div>
      </footer>
    </div>
  );
}
