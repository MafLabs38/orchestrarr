import classNames from 'classnames';
import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';

import * as icons from 'Helpers/Props/icons';
import { iconSizes } from 'Helpers/Props/sizes';
import { describeAge } from 'Utilities/describe';
import translate from 'Utilities/translate';

import styles from './NotificationBell.module.css';
import useDismissed from './useDismissed';
import useNotifications, { categories, type Notification, type NotificationCategory } from './useNotifications';

// Each category has its colour (in the style sheet), its icon and its name, so it is never told by the colour alone (ADR 0090)
const looks = {
  security: { icon: icons.SECURITY, name: 'NotificationCategorySecurity' },
  work: { icon: icons.WORK, name: 'NotificationCategoryWork' },
  agents: { icon: icons.AGENT, name: 'NotificationCategoryAgents' },
  setup: { icon: icons.OPTIONS, name: 'NotificationCategorySetup' },
} as const satisfies Record<NotificationCategory, { icon: unknown; name: Parameters<typeof translate>[0] }>;

function Title({ notification, onFollow }: Readonly<{ notification: Notification; onFollow: () => void }>) {
  const { link, title } = notification;
  if (link?.to) {
    return (
      <Link className={styles.title} to={link.to} onClick={onFollow}>
        {title}
        <icons.NEXT size={14} aria-hidden="true" className={styles.follow} />
      </Link>
    );
  }
  if (link?.href) {
    return (
      <a className={styles.title} href={link.href} target="_blank" rel="noopener noreferrer">
        {title}
        <icons.EXTERNAL size={13} aria-label={translate('NotificationOnForge')} className={styles.follow} />
      </a>
    );
  }
  return <strong className={styles.title}>{title}</strong>;
}

function Item({
  notification,
  now,
  onClear,
  onFollow,
}: Readonly<{ notification: Notification; now: number; onClear: () => void; onFollow: () => void }>) {
  const look = looks[notification.category];
  return (
    <li className={classNames(styles.item, styles[notification.category])}>
      <look.icon size={iconSizes.SMALL} className={styles.icon} aria-hidden="true" />
      <div className={styles.body}>
        <div className={styles.head}>
          {notification.important ? (
            <span className={styles.important} role="img" aria-label={translate('NotificationImportant')}>
              !
            </span>
          ) : null}
          <Title notification={notification} onFollow={onFollow} />
        </div>
        <p className={styles.text} title={notification.text}>
          {notification.text}
        </p>
        {notification.items ? (
          <ul className={styles.items}>
            {notification.items.map((item) => (
              <li key={item.text}>
                {item.href ? (
                  <a href={item.href} target="_blank" rel="noopener noreferrer">
                    {item.text}
                  </a>
                ) : (
                  item.text
                )}
              </li>
            ))}
          </ul>
        ) : null}
        {notification.at ? (
          <time className={styles.time} dateTime={notification.at}>
            {translate('NotificationAgo', { age: describeAge(now - Date.parse(notification.at)) })}
          </time>
        ) : null}
      </div>
      <button
        type="button"
        className={styles.clear}
        aria-label={translate('NotificationClear', { title: notification.title })}
        title={translate('NotificationClearOne')}
        onClick={onClear}
      >
        <icons.CLEAR size={16} aria-hidden="true" />
      </button>
    </li>
  );
}

// A bell in the header instead of a banner on every screen: what needs attention is counted, and read when asked for. An important one (it lowers
// security or stops the work) is marked with an exclamation mark, and the bell says so before it is opened. Each notification leads where it is
// about, and can be cleared (ADR 0090).
export default function NotificationBell() {
  const { notifications: all, readAt } = useNotifications();
  const { cleared, clear } = useDismissed(
    all.map((notification) => notification.id),
    readAt,
  );
  const notifications = all.filter((notification) => !cleared.has(notification.id));
  const [open, setOpen] = useState(false);
  // The ages are counted from when the bell was opened
  const [openedAt, setOpenedAt] = useState(0);
  const container = useRef<HTMLDivElement>(null);
  const important = notifications.filter((notification) => notification.important).length;

  useEffect(() => {
    if (!open) {
      return undefined;
    }
    const close = (event: MouseEvent | KeyboardEvent) => {
      if (
        event instanceof KeyboardEvent ? event.key === 'Escape' : !container.current?.contains(event.target as Node)
      ) {
        setOpen(false);
      }
    };
    document.addEventListener('mousedown', close);
    document.addEventListener('keydown', close);
    return () => {
      document.removeEventListener('mousedown', close);
      document.removeEventListener('keydown', close);
    };
  }, [open]);

  return (
    <div className={styles.container} ref={container}>
      <button
        type="button"
        className={styles.bell}
        aria-expanded={open}
        aria-haspopup="true"
        aria-label={translate('NotificationsLabel', { count: notifications.length })}
        onClick={() => {
          setOpenedAt(Date.now());
          setOpen((current) => !current);
        }}
      >
        <icons.BELL size={iconSizes.MEDIUM} />
        {notifications.length > 0 ? (
          <span className={important > 0 ? styles.countImportant : styles.count}>
            {important > 0 ? '!' : notifications.length}
          </span>
        ) : null}
      </button>
      {open ? (
        <section className={styles.panel} aria-label={translate('NotificationsTitle')}>
          <div className={styles.top}>
            <strong>{translate('NotificationsTitle')}</strong>
            {notifications.length > 0 ? (
              <button
                type="button"
                className={styles.clearAll}
                onClick={() => clear(notifications.map((notification) => notification.id))}
              >
                {translate('NotificationClearAll')}
              </button>
            ) : null}
          </div>
          <ul className={styles.legend} aria-label={translate('NotificationLegend')}>
            {categories.map((category) => {
              const look = looks[category];
              const count = notifications.filter((notification) => notification.category === category).length;
              return (
                <li
                  key={category}
                  className={classNames(styles.legendItem, styles[category], count === 0 && styles.none)}
                >
                  <look.icon size={13} aria-hidden="true" />
                  {translate(look.name)}
                  <span className={styles.legendCount}>{count}</span>
                </li>
              );
            })}
          </ul>
          {notifications.length === 0 ? (
            <p className={styles.empty}>{translate('NotificationsNone')}</p>
          ) : (
            <ul className={styles.list}>
              {notifications.map((notification) => (
                <Item
                  key={notification.id}
                  notification={notification}
                  now={openedAt}
                  onClear={() => clear([notification.id])}
                  onFollow={() => setOpen(false)}
                />
              ))}
            </ul>
          )}
        </section>
      ) : null}
    </div>
  );
}
