import { useEffect, useState, useSyncExternalStore } from 'react';
import Intake from './employee/Intake';
import Receipt from './employee/Receipt';
import SignIn from './employee/SignIn';
import {
  accessFailure, companyEndpoint, employeeRoutes, endCompanySession, isCaseId, loadPolicy,
} from './employee/employeeApi';
import type { AccessFailure, EmployeeCase, IntakePolicy } from './employee/employeeApi';
import Banner, { LiveStatus } from './shared/ui';
import WorkspaceShell from './shared/WorkspaceShell';

type WorkspaceRole = 'employee' | 'case-staff' | 'independent-team' | 'oversight';

type AuthenticatedWorkspace = Readonly<{
  roles: readonly WorkspaceRole[];
  signOut: () => Promise<void>;
}>;

const overview = { href: '#/workspace', label: 'Overview', title: 'Workplace Grievances' };

const rolePages = [
  { href: employeeRoutes.grievances, label: 'My grievances', role: 'employee' },
  { href: employeeRoutes.intake, label: 'Submit a grievance', role: 'employee' },
  { href: '#/case-operations', label: 'Case operations', role: 'case-staff' },
  { href: '#/independent-queue', label: 'Independent queue', role: 'independent-team' },
  { href: '#/reports', label: 'Reports', role: 'oversight' },
] as const;

function subscribeToLocation(notify: () => void) {
  window.addEventListener('hashchange', notify);
  window.addEventListener('popstate', notify);
  return () => {
    window.removeEventListener('hashchange', notify);
    window.removeEventListener('popstate', notify);
  };
}

function getLocation() {
  const { hash, pathname } = window.location;
  return hash || (pathname.startsWith('/employee/') ? `#${pathname}` : '');
}

function getInitialLocation() {
  return '';
}

export default function App({ session = null }: { session?: AuthenticatedWorkspace | null }) {
  const location = useSyncExternalStore(subscribeToLocation, getLocation, getInitialLocation);
  const [access, setAccess] = useState<IntakePolicy | AccessFailure>();
  const [committed, setCommitted] = useState<EmployeeCase>();
  const [sessionState, setSessionState] = useState<'active' | 'clearing' | 'signed-out'>('active');
  const [company] = useState(() => ({
    signIn: companyEndpoint('signin'), signOut: companyEndpoint('signout'),
  }));
  const isEmployeeRoute = location.startsWith('#/employee/');
  const receiptMatch = /^#\/employee\/receipt\/([^/]+)$/.exec(location);
  const receiptId = receiptMatch && isCaseId(receiptMatch[1]) ? receiptMatch[1] : undefined;
  const isCaseRoute = /^#\/employee\/cases\/[^/]+$/.test(location);
  const canEndSession = !!(session || company.signOut);
  const canUseEmployeeRoutes = !session || session.roles.includes('employee');
  const policy = canUseEmployeeRoutes && typeof access === 'object' ? access : undefined;

  useEffect(() => {
    if (!isEmployeeRoute || !canUseEmployeeRoutes || sessionState !== 'active') return undefined;
    const request = new AbortController();
    void loadPolicy(request.signal).then((form) => {
      if (!request.signal.aborted) setAccess(canEndSession ? form : 'unavailable');
    }).catch((error: unknown) => {
      if (!request.signal.aborted) setAccess(accessFailure(error) ?? 'unavailable');
    });
    return () => request.abort();
  }, [canEndSession, canUseEmployeeRoutes, isEmployeeRoute, sessionState]);

  useEffect(() => subscribeToLocation(() => {
    const next = getLocation();
    setCommitted((current) => (
      current && next === employeeRoutes.receipt(current.caseId) ? current : undefined
    ));
    if (!next.startsWith('#/employee/')) setAccess(undefined);
  }), []);

  function denyEmployeeAccess(failure: AccessFailure) {
    setCommitted(undefined);
    setAccess(failure);
  }

  async function signOut() {
    setSessionState('clearing');
    setCommitted(undefined);
    setAccess(undefined);
    if (session) await session.signOut();
    else if (company.signOut) await endCompanySession(company.signOut);
    setSessionState('signed-out');
    window.location.hash = employeeRoutes.signIn;
  }

  const pages = [overview, ...rolePages.filter(({ role }) => {
    if (sessionState !== 'active') return false;
    if (role === 'employee' && isEmployeeRoute) return !!policy;
    return session?.roles.includes(role) || (role === 'employee' && !!policy);
  })];
  const activePage = pages.find(({ href }) => href === location);
  const isOverview = !location || location === overview.href;
  const blocking = sessionState !== 'active';
  const showSignOut = sessionState === 'clearing'
    || (!blocking && canEndSession && (!!session || !!policy));
  let content;

  if (sessionState === 'clearing') {
    content = <Banner title="Workspace locked">Your information has been cleared from this workspace.</Banner>;
  } else if (sessionState === 'signed-out') {
    content = <SignIn outcome="sign-in-required"
      signInUrl={company.signOut ? company.signIn : undefined} />;
  } else if (!isEmployeeRoute) {
    content = (
      <>
        <div className="workspace-hero">
          <h1>{isOverview ? overview.title : (activePage?.label ?? 'Workspace unavailable')}</h1>
          {isOverview && <p>Employee relations workspace</p>}
        </div>
        {session && isOverview && <p>Choose a workspace area from the navigation.</p>}
        {!session && !policy && (
          <Banner title="Pilot access unavailable">
            {company.signIn && company.signOut ? (
              <a href={employeeRoutes.signIn}>Employee company sign-in</a>
            ) : 'The pilot is not enabled.'}
          </Banner>
        )}
        {session && !isOverview && (
          <Banner title="Workspace area unavailable">
            {activePage ? 'This workspace area is not available yet.' : 'Return to the workspace overview.'}
          </Banner>
        )}
      </>
    );
  } else if (!canUseEmployeeRoutes) {
    content = <SignIn outcome="not-eligible" />;
  } else if (!access) {
    content = <LiveStatus>Checking employee access…</LiveStatus>;
  } else if (typeof access === 'string') {
    content = <SignIn outcome={access} signInUrl={company.signOut ? company.signIn : undefined} />;
  } else if (location === employeeRoutes.intake) {
    content = <Intake initialPolicy={access} onAccessFailure={denyEmployeeAccess}
      onCommitted={(receipt, latestPolicy) => {
        setAccess(latestPolicy);
        setCommitted(receipt);
        window.location.hash = employeeRoutes.receipt(receipt.caseId);
      }} />;
  } else if (receiptId) {
    content = <Receipt key={receiptId} caseId={receiptId} modes={access.modes}
      committed={committed?.caseId === receiptId ? committed : undefined}
      onAccessFailure={denyEmployeeAccess} />;
  } else if (location === employeeRoutes.signIn) {
    content = <h1>Signed in to Workplace Grievances</h1>;
  } else if (isCaseRoute || location === employeeRoutes.grievances) {
    const trackerTitle = isCaseRoute ? 'Case details' : 'My grievances';
    content = (
      <div className="employee-stack">
        <h1>{trackerTitle}</h1>
        <Banner title="Tracker unavailable">This workspace area is not available yet.</Banner>
        {isCaseRoute && <a href={employeeRoutes.grievances}>Back to my grievances</a>}
      </div>
    );
  } else {
    content = <Banner title="Workspace area unavailable">Return to My grievances or submit a grievance.</Banner>;
  }

  return (
    <WorkspaceShell
      navigation={pages}
      activeHref={isOverview ? overview.href : (isCaseRoute ? employeeRoutes.grievances : activePage?.href)}
      pageKey={location}
      onSignOut={showSignOut ? signOut : undefined}
    >
      {content}
    </WorkspaceShell>
  );
}
