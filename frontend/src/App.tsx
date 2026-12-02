import { useCallback, useEffect, useState, useSyncExternalStore } from 'react';
import EmployeeCase, { CaseUnavailable } from './employee/EmployeeCase';
import Intake from './employee/Intake';
import MyGrievances from './employee/MyGrievances';
import Receipt from './employee/Receipt';
import SignIn from './employee/SignIn';
import {
  accessFailure, companyEndpoint, employeeRoutes, endCompanySession, isCaseId, loadPolicy,
} from './employee/employeeApi';
import type { AccessFailure, EmployeeCase as CommittedCase, IntakePolicy } from './employee/employeeApi';
import PilotTrends from './oversight/PilotTrends';
import { confirmOversightAccess, readApprovedViews, trendsRoute } from './oversight/oversightApi';
import Banner, { LiveStatus } from './shared/ui';
import WorkspaceShell from './shared/WorkspaceShell';
import CaseWorkspace from './staff/CaseWorkspace';
import Queue from './staff/Queue';
import { loadStaffSession, sections, staffRoutes } from './staff/staffApi';
import type { QueueKind } from './staff/staffApi';

type WorkspaceRole = 'employee' | 'case-staff' | 'independent-team' | 'oversight';

type AuthenticatedWorkspace = Readonly<{
  roles: readonly WorkspaceRole[];
  signOut: () => Promise<void>;
}>;

const overview = { href: '#/workspace', label: 'Overview', title: 'Workplace Grievances' };

const rolePages = [
  { href: employeeRoutes.grievances, label: 'My grievances', role: 'employee' },
  { href: employeeRoutes.intake, label: 'Submit a grievance', role: 'employee' },
  { href: trendsRoute, label: 'Reports', role: 'oversight' },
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
  const { hash, pathname, search } = window.location;
  if (hash) return hash;
  if (pathname.startsWith('/staff/')) return `#${pathname}${search}`;
  if (`#${pathname}` === trendsRoute) return trendsRoute;
  return pathname.startsWith('/employee/') ? `#${pathname}` : '';
}

function getInitialLocation() {
  return '';
}

export default function App({ session = null, discoverStaff = false }: {
  session?: AuthenticatedWorkspace | null;
  discoverStaff?: boolean;
}) {
  const location = useSyncExternalStore(subscribeToLocation, getLocation, getInitialLocation);
  const [access, setAccess] = useState<IntakePolicy | AccessFailure>();
  const [committed, setCommitted] = useState<CommittedCase>();
  const [transferred, setTransferred] = useState(false);
  const [sessionState, setSessionState] = useState<'active' | 'clearing' | 'signed-out'>('active');
  const [verifiedStaffKind, setVerifiedStaffKind] = useState<QueueKind>();
  const [verifiedOversight, setVerifiedOversight] = useState<boolean>();
  const [oversightViews] = useState(readApprovedViews);
  const [company] = useState(() => ({
    signIn: companyEndpoint('signin'), signOut: companyEndpoint('signout'),
  }));
  const isEmployeeRoute = location.startsWith('#/employee/');
  const isStaffRoute = location.startsWith('#/staff/');
  const isOversightRoute = location === trendsRoute;
  const canUseOversight = session ? session.roles.includes('oversight') : verifiedOversight === true;
  const discoverOversight = !session && oversightViews.length > 0 && sessionState === 'active';
  const staffCaseMatch = /^#\/staff\/cases\/([^/]+)(?:\/([^/]+))?$/.exec(location);
  const staffSection = sections.find(({ id }) => id === (staffCaseMatch?.[2] ?? 'triage'))?.id;
  const injectedStaffKind = session?.roles.includes('independent-team') ? 'independent'
    : session?.roles.includes('case-staff') ? 'hr' : undefined;
  const staffKind = session ? injectedStaffKind : verifiedStaffKind;
  const canUseStaffRoutes = !session || !!injectedStaffKind;
  const receiptMatch = /^#\/employee\/receipt\/([^/]+)$/.exec(location);
  const receiptId = receiptMatch && isCaseId(receiptMatch[1]) ? receiptMatch[1] : undefined;
  const caseMatch = /^#\/employee\/cases\/([^/]+)$/.exec(location);
  const caseId = caseMatch?.[1];
  const canEndSession = !!(session || company.signOut);
  const canUseEmployeeRoutes = !session || session.roles.includes('employee');
  const policy = canUseEmployeeRoutes && typeof access === 'object' ? access : undefined;

  useEffect(() => {
    if (!discoverStaff || session || sessionState !== 'active') return undefined;
    const request = new AbortController();
    void loadStaffSession(request.signal).then((kind) => {
      if (!request.signal.aborted) setVerifiedStaffKind(kind);
    }).catch(() => {
      if (!request.signal.aborted) setVerifiedStaffKind(undefined);
    });
    return () => request.abort();
  }, [discoverStaff, session, sessionState]);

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
    if (next !== staffRoutes.queue) setTransferred(false);
  }), []);

  useEffect(() => {
    if (!discoverOversight) return undefined;
    const request = new AbortController();
    void confirmOversightAccess(request.signal).then((allowed) => {
      if (!request.signal.aborted) setVerifiedOversight(allowed);
    }).catch(() => {
      if (!request.signal.aborted) setVerifiedOversight(false);
    });
    return () => request.abort();
  }, [discoverOversight]);

  const denyEmployeeAccess = useCallback((failure: AccessFailure) => {
    setCommitted(undefined);
    setAccess(failure);
  }, []);

  async function signOut() {
    setSessionState('clearing');
    setCommitted(undefined);
    setAccess(undefined);
    setTransferred(false);
    setVerifiedStaffKind(undefined);
    setVerifiedOversight(undefined);
    if (session) await session.signOut();
    else if (company.signOut) await endCompanySession(company.signOut);
    setSessionState('signed-out');
    window.location.hash = employeeRoutes.signIn;
  }

  const pages = [overview, ...rolePages.filter(({ role }) => {
    if (sessionState !== 'active') return false;
    if (role === 'oversight') return canUseOversight;
    if (isOversightRoute) return false;
    return isEmployeeRoute ? !!policy : !!(session?.roles.includes(role) || policy);
  }), ...(!isOversightRoute && staffKind && sessionState === 'active' ? [{
    href: staffRoutes.queue, label: staffKind === 'independent' ? 'Independent queue' : 'Case operations',
  }] : [])];
  const activePage = pages.find(({ href }) => href === location);
  const isOverview = !location || location === overview.href;
  const blocking = sessionState !== 'active';
  const showSignOut = sessionState === 'clearing'
    || (!blocking && canEndSession
      && (!!session || !!policy || !!staffKind || isStaffRoute || canUseOversight));
  let content;

  if (sessionState === 'clearing') {
    content = <Banner title="Workspace locked">Your information has been cleared from this workspace.</Banner>;
  } else if (sessionState === 'signed-out') {
    content = <SignIn outcome="sign-in-required"
      signInUrl={company.signOut ? company.signIn : undefined} />;
  } else if (isOversightRoute) {
    if (canUseOversight) {
      content = <PilotTrends views={oversightViews} />;
    } else if (discoverOversight && verifiedOversight === undefined) {
      content = <LiveStatus>Checking oversight access…</LiveStatus>;
    } else {
      content = <Banner title="Workspace unavailable">This restricted workspace cannot be accessed.</Banner>;
    }
  } else if (isStaffRoute) {
    if (canUseStaffRoutes && (location === staffRoutes.queue || location === staffRoutes.closed)) {
      const status = location === staffRoutes.closed ? 'closed' : 'open';
      content = <Queue key={status} status={status} kind={staffKind}
        notice={transferred ? 'Case transferred.' : undefined} />;
    } else if (canUseStaffRoutes && staffCaseMatch && staffSection && isCaseId(staffCaseMatch[1])) {
      const caseId = staffCaseMatch[1];
      content = <CaseWorkspace key={`${injectedStaffKind}:${caseId}:${staffSection === 'messages'}`}
        caseId={caseId} section={staffSection}
        onTransfer={() => {
          setTransferred(true);
          window.location.hash = staffRoutes.queue;
        }} />;
    } else {
      content = <Banner title="Case unavailable">This staff workspace area cannot be accessed.</Banner>;
    }
  } else if (!isEmployeeRoute) {
    content = (
      <>
        <div className="workspace-hero">
          <h1>{isOverview ? overview.title : (activePage?.label ?? 'Workspace unavailable')}</h1>
          {isOverview && <p>Employee relations workspace</p>}
        </div>
        {(session || staffKind || canUseOversight) && isOverview
          && <p>Choose a workspace area from the navigation.</p>}
        {!session && !policy && !staffKind && !canUseOversight && (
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
    content = caseId ? <CaseUnavailable /> : <SignIn outcome="not-eligible" />;
  } else if (!access) {
    content = <LiveStatus>Checking employee access…</LiveStatus>;
  } else if (typeof access === 'string') {
    content = caseId ? <CaseUnavailable /> : (
      <SignIn outcome={access} signInUrl={company.signOut ? company.signIn : undefined} />
    );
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
  } else if (location === employeeRoutes.grievances) {
    content = <MyGrievances policy={access} onAccessFailure={denyEmployeeAccess} />;
  } else if (caseId) {
    content = isCaseId(caseId) ? <EmployeeCase key={caseId} caseId={caseId} policy={access} /> : <CaseUnavailable />;
  } else {
    content = <Banner title="Workspace area unavailable">Return to My grievances or submit a grievance.</Banner>;
  }

  return (
    <WorkspaceShell
      navigation={pages}
      activeHref={isOverview ? overview.href : (
        caseId ? employeeRoutes.grievances : isStaffRoute ? staffRoutes.queue : activePage?.href
      )}
      pageKey={location}
      onSignOut={showSignOut ? signOut : undefined}
    >
      {content}
    </WorkspaceShell>
  );
}
