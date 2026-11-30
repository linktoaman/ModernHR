export type CaseMessage = {
  messageId: string;
  text: string;
  sentAt: string;
  senderSide: 'reporter' | 'staff';
  senderLabel: string;
};

export type MessageSubmission = { text: string; retryToken: string };

export function isTimestamp(value: unknown): value is string {
  return typeof value === 'string' && Number.isFinite(Date.parse(value));
}

export function isCaseMessage(value: unknown): value is CaseMessage {
  if (!value || typeof value !== 'object') return false;
  const message = value as Partial<CaseMessage>;
  return typeof message.messageId === 'string' && message.messageId.length > 0
    && typeof message.text === 'string' && isTimestamp(message.sentAt)
    && typeof message.senderLabel === 'string'
    && (message.senderSide === 'reporter' || message.senderSide === 'staff');
}
