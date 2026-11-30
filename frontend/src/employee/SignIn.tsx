import { Card } from '../shared/ui';
import type { AccessFailure } from './employeeApi';

const messages = {
  'sign-in-required': {
    title: 'Company sign-in required',
    description: 'Use your company account to access the grievance workspace.',
  },
  'not-eligible': {
    title: 'Not eligible for the pilot',
    description: 'This company account does not have access to the grievance workspace.',
  },
  unavailable: {
    title: 'Grievance workspace unavailable',
    description: 'The grievance workspace is currently unavailable. Try again later.',
  },
};

export default function SignIn({ outcome, signInUrl }: {
  outcome: AccessFailure;
  signInUrl?: string;
}) {
  const { title, description } = messages[outcome];
  return (
    <Card className="employee-stack">
      <h1>{title}</h1>
      <p>{description}</p>
      {outcome === 'sign-in-required' && (signInUrl ? (
        <p><a className="outlined-button employee-action" href={signInUrl}>Sign in with company account</a></p>
      ) : <p>Company sign-in is not currently available.</p>)}
    </Card>
  );
}
