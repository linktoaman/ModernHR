import { useSyncExternalStore } from 'react';
import Banner from './shared/ui';
import WorkspaceShell from './shared/WorkspaceShell';

type WorkspaceRole = 'employee' | 'case-staff' | 'independent-team' | 'oversight';

type AuthenticatedWorkspace = Readonly<{
  roles: readonly WorkspaceRole[];
  signOut: () => Promise<void>;
}>;

const overview = { href: '#/workspace', label: 'Overview', title: 'Workplace Grievances' };

const rolePages = [
  { href: '#/raise', label: 'Raise a grievance', role: 'employee' },
  { href: '#/my-cases', label: 'My cases', role: 'employee' },
  { href: '#/case-operations', label: 'Case operations', role: 'case-staff' },
  { href: '#/independent-queue', label: 'Independent queue', role: 'independent-team' },
  { href: '#/reports', label: 'Reports', role: 'oversight' },
] as const;

function subscribeToLocation(notify: () => void) {
  window.addEventListener('hashchange', notify);
  return () => window.removeEventListener('hashchange', notify);
}

function getLocation() {
  return window.location.hash;
}

function getInitialLocation() {
  return '';
}

export default function App({ session = null }: { session?: AuthenticatedWorkspace | null }) {
  const location = useSyncExternalStore(subscribeToLocation, getLocation, getInitialLocation);
  const pages = [overview, ...rolePages.filter(({ role }) => session?.roles.includes(role))];
  const activePage = pages.find(({ href }) => href === location);
  const isOverview = !location || location === overview.href;
  let title = 'Workspace unavailable';

  if (isOverview) {
    title = overview.title;
  } else if (activePage) {
    title = activePage.label;
  }

  return (
    <WorkspaceShell
      navigation={pages}
      activeHref={isOverview ? overview.href : activePage?.href}
      pageKey={location}
      onSignOut={session?.signOut}
    >
      <div className="workspace-hero">
        <h1>{title}</h1>
        {isOverview && <p>Employee relations workspace</p>}
      </div>
      {session && isOverview && <p>Choose a workspace area from the navigation.</p>}
      {!session && <Banner title="Pilot access unavailable">The pilot is not enabled.</Banner>}
      {session && !isOverview && (
        <Banner title="Workspace area unavailable">
          {activePage ? 'This workspace area is not available yet.' : 'Return to the workspace overview.'}
        </Banner>
      )}
    </WorkspaceShell>
  );
}
