// What a participant thought of a session (gap part G34, line B164; FR-HRM-LND-03): a rating of 1 to 5 and a text, from the own learning page once the session is over. The form says who reads it.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, SelectField, TextAreaField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { learningApi, type Feedback, type MyEnrolment } from '../../api/learning';
import { useAnswerWords, useChange } from '../../app/answer';
import { useNumber } from './learning-parts';
import './learning-messages';

const RATINGS = ['5', '4', '3', '2', '1'];

/** "4 of 5" and the text, as given. */
export function FeedbackText({ value }: { value: Feedback }) {
  const { t } = useText();
  const number = useNumber();
  return <>{t('lrn.feedback.of', { rating: number(String(value.rating)) })}{value.comment ? <>: <bdi>{value.comment}</bdi></> : null}</>;
}

export function FeedbackDialog({ enrolment, course, onClose }: { enrolment: MyEnrolment; course: string; onClose: () => void }) {
  const { t } = useText();
  const number = useNumber();
  const queryClient = useQueryClient();
  const [rating, setRating] = useState(enrolment.feedback ? String(enrolment.feedback.rating) : '');
  const [comment, setComment] = useState(enrolment.feedback?.comment ?? '');
  const change = useChange(useAnswerWords(t('lrn.error.generic')), () => queryClient.invalidateQueries({ queryKey: ['hrm', 'learning', 'my'] }));
  const send = () => { void change.run(() => learningApi.feedback(enrolment.id, Number(rating), comment.trim()), async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); onClose(); }); };
  return (
    <Dialog title={t('lrn.feedback.title', { course })} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('lrn.cancel')}</Button>
        <Button variant="primary" isDisabled={rating === ''} isPending={change.busy} onPress={send}>{t('lrn.feedback.send')}</Button>
      </>}>
      <p className="erp-muted">{t('lrn.feedback.who')}</p>
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      <SelectField label={t('lrn.feedback.rating')} help={t('lrn.feedback.rating.help')} isRequired value={rating} onChange={setRating} options={RATINGS.map((r) => ({ id: r, label: number(r) }))} />
      <TextAreaField label={t('lrn.feedback.comment')} maxLength={2000} value={comment} onChange={setComment} />
    </Dialog>
  );
}
