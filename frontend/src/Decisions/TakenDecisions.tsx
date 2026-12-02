import { Link } from 'react-router-dom';

import CapabilityHint from 'Components/CapabilityHint';
import Label from 'Components/Label';
import { historyOf } from 'Flow/HistoryPage';
import { lotName, operationLook, operationsOf, placeName } from 'Flow/operationState';
import { useFlowBoard } from 'Flow/useFlowBoard';
import useNow from 'Helpers/Hooks/useNow';
import { iconSizes } from 'Helpers/Props/sizes';
import { useValidatePlan } from 'Missions/useMissions';
import useSystemStatus from 'System/useSystemStatus';
import { describeAge, describeOutcomeNote } from 'Utilities/describe';
import translate from 'Utilities/translate';

import styles from './TakenDecisions.module.css';
import useProblems from './useProblems';

// What is going on first (in process, then in the line), then what is over, the newest first

// The decisions taken (ADR 0056): each row that was validated, with what became of it, live, from the same reading as the Flow screen
export default function TakenDecisions() {
  const { data: board } = useFlowBoard();
  const now = useNow(15_000);
  const operations = operationsOf(board);
  // A decision taken that waits for the maintainer, failed or was put aside is validated again from here, never offered again as a decision to take (the maintainer, 2026-12-01)
  const { data: problems } = useProblems();
  const validate = useValidatePlan();
  // Only an operator validates: the button is what the selection bar does, for one row
  const { data: status } = useSystemStatus();
  const canValidate = status?.approvals.isOperator ?? false;
  const rowOf = new Map((problems?.rows ?? []).map((row) => [row.problemId, row]));
  return (
    <section className={styles.taken} aria-label={translate('DecisionsTaken')}>
      <h2 className={styles.title}>{translate('DecisionsTaken')}</h2>
      <p className={styles.description}>{translate('DecisionsTakenDescription')}</p>
      {operations.length === 0 ? (
        <CapabilityHint>{translate('DecisionsTakenEmpty')}</CapabilityHint>
      ) : (
        <div className={styles.wrap}>
          <table className={styles.table}>
            <thead>
              <tr>
                <th>{translate('ColumnOperation')}</th>
                <th>{translate('FlowLot')}</th>
                <th>{translate('ColumnWhere')}</th>
                <th>{translate('ColumnState')}</th>
                <th>{translate('ColumnSince')}</th>
              </tr>
            </thead>
            <tbody>
              {operations.map((operation) => {
                const look = operationLook(operation.state);
                return (
                  <tr key={operation.problemId}>
                    <td className={styles.operation}>
                      <Link to={historyOf(operation.problemId)}>{operation.title}</Link>
                    </td>
                    <td>{lotName(operation.repository)}</td>
                    <td>{placeName(operation.place)}</td>
                    <td>
                      <Label kind={look.kind}>
                        <look.Icon size={iconSizes.SMALL} aria-hidden="true" />
                        {look.text}
                      </Label>
                      {operation.detail ? (
                        <p className={styles.detail} title={describeOutcomeNote(operation.detail) ?? undefined}>
                          {describeOutcomeNote(operation.detail)}
                        </p>
                      ) : null}
                      {canValidate &&
                      (operation.state === 'escalated' || operation.state === 'putAside') &&
                      rowOf.get(operation.problemId)?.goesUpTo !== 'noAction' &&
                      rowOf.has(operation.problemId) ? (
                        <button
                          type="button"
                          className={styles.again}
                          disabled={validate.isPending}
                          aria-label={`${translate('ValidateAgain')}: ${operation.title}`}
                          onClick={() => {
                            const row = rowOf.get(operation.problemId);
                            if (row) {
                              validate.mutate([
                                { id: row.id, headSha: row.headSha ?? '', stopBeforeProduction: false },
                              ]);
                            }
                          }}
                        >
                          {translate('ValidateAgain')}
                        </button>
                      ) : null}
                    </td>
                    <td>{describeAge(now - Date.parse(operation.since))}</td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}
