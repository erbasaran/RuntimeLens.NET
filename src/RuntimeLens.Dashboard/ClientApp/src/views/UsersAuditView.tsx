import React, { useEffect, useState } from 'react';
import { Boxes, CheckCircle2, ClipboardList, Lock, Pencil, Plus, Trash2, Users, XCircle } from 'lucide-react';
import type { AuditEntryDto, DashboardUserDto, DashboardUserRole, PagedResult } from '../types';
import { Field, FieldGroup, FormError, PasswordInput, RoleBadge } from '../components/FormFields';
import { SelectDropdown } from '../components/SelectDropdown';
import { Badge, Checkbox, ConfirmModal, EmptyState, FilterChip, Pagination, QueryView, SearchInput, Segmented, SlideOverDrawer } from '../components/UiPrimitives';
import { ApiError, apiMutate, formatApiError } from '../lib/api';
import { auditDetails } from '../lib/audit';
import { getBootConfig, isRestrictedToServices } from '../lib/config';
import { formatRelativeTime, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { globalFilterParams } from '../lib/timeRange';
import { useDebounced, useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const AUDIT_ACTIONS = [
  'LoginSuccess', 'LoginFailed', 'Logout', 'ProfileUpdated', 'UserCreated', 'UserUpdated', 'UserDeleted', 'DashboardCreated', 'DashboardUpdated', 'DashboardDeleted', 'PublicShareUpdated',
  'AlertAcknowledged', 'AlertsCleared', 'NotificationConfigUpdated', 'NotificationChannelCreated', 'NotificationChannelUpdated', 'NotificationChannelDeleted', 'NotificationTestSent',
  'TelemetryCleared', 'ExportTraces', 'ExportLogs',
];
const FORM_ID = 'rl-user-form';
const MIN_PASSWORD_LENGTH = 8;

export const UsersAuditView: React.FC<ViewProps> = (props) => {
  const { t } = usePrefs();
  const { params, setParams } = props;
  if (isRestrictedToServices()) return <UserList {...props} />;
  const tab = params.tab === 'audit' ? 'audit' : 'users';
  return (
    <div className="space-y-4">
      <Segmented
        label={t('NavUsers')}
        value={tab}
        onChange={(id) => setParams({ tab: id === 'users' ? '' : id, page: '' })}
        items={[
          { id: 'users', label: t('UsersTab') },
          { id: 'audit', label: t('AuditTab') },
        ]}
      />
      {tab === 'users' ? <UserList {...props} /> : <AuditLog {...props} />}
    </div>
  );
};

const UserList: React.FC<ViewProps> = ({ refreshKey, notify }) => {
  const { t } = usePrefs();
  const self = getBootConfig().currentUser;
  const query = useQuery<DashboardUserDto[]>('/api/users', undefined, refreshKey);
  const [edited, setEdited] = useState<DashboardUserDto | 'new' | null>(null);
  const [deleted, setDeleted] = useState<DashboardUserDto | null>(null);

  const remove = async (user: DashboardUserDto) => {
    setDeleted(null);
    try {
      await apiMutate('DELETE', `/api/users/${encodeURIComponent(user.id)}`);
      notify(t('UserDeletedMsg'), 'ok');
      query.reload();
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    }
  };

  return (
    <>
      <QueryView query={query}>
        {(users) => (
          <section className="rl-panel overflow-hidden">
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-borderc-subtle px-4 py-3">
              <p className="min-w-0 flex-1 basis-64 text-xs text-ink-muted">{t('UsersSubtitle')}</p>
              <button type="button" onClick={() => setEdited('new')} className="rl-btn-primary">
                <Plus className="h-3.5 w-3.5" />
                {t('AddUser')}
              </button>
            </div>
            <div className="overflow-x-auto">
              <table className="rl-table">
                <thead>
                  <tr>
                    <th>{t('ColUser')}</th>
                    <th>{t('ColRole')}</th>
                    <th>{t('ServiceAccessScope')}</th>
                    <th>{t('ColStatus')}</th>
                    <th>{t('LastLogin')}</th>
                    <th>{t('CreatedAt')}</th>
                    <th className="w-20" />
                  </tr>
                </thead>
                <tbody>
                  {users.map((user) => {
                    const services = user.allowedServices ?? [];
                    return (
                      <tr key={user.id}>
                        <td className="min-w-44">
                          <div className="font-semibold">{user.displayName || user.username}</div>
                          <div className="mt-0.5 font-mono text-2xs text-ink-muted">@{user.username}</div>
                        </td>
                        <td>
                          <RoleBadge role={user.role} isRoot={user.isRoot} />
                        </td>
                        <td>
                          {user.isRoot || user.allServicesAccess !== false ? (
                            <span className="text-ink-secondary">{t('AllServices')}</span>
                          ) : (
                            <span className="block max-w-64 truncate" title={services.join(', ')}>
                              {services.join(', ')}
                            </span>
                          )}
                        </td>
                        <td>
                          <Badge tone={user.isActive ? 'ok' : 'neutral'}>{t(user.isActive ? 'StatusActive' : 'StatusDisabled')}</Badge>
                        </td>
                        <td className="whitespace-nowrap text-ink-secondary" title={user.lastLoginAtUtc ? formatTimestamp(user.lastLoginAtUtc, false) : undefined}>
                          {user.lastLoginAtUtc ? formatRelativeTime(user.lastLoginAtUtc) : t('Never')}
                        </td>
                        <td className="whitespace-nowrap text-ink-muted tabular-nums">{formatTimestamp(user.createdAtUtc, false).slice(0, 10)}</td>
                        <td>
                          <div className="flex justify-end gap-1.5">
                            {(!user.isRoot || self?.isRoot) && (
                              <button type="button" onClick={() => setEdited(user)} className="rl-btn h-7 w-7 px-0" title={t('EditUser')} aria-label={`${t('EditUser')}: ${user.username}`}>
                                <Pencil className="h-3.5 w-3.5" />
                              </button>
                            )}
                            {user.isRoot ? (
                              <span className="inline-flex h-7 w-7 items-center justify-center text-ink-muted" title={t('RootProtectedHint')}>
                                <Lock className="h-3.5 w-3.5" aria-label={t('RootProtectedHint')} />
                              </span>
                            ) : (
                              user.id !== self?.id && (
                                <button type="button" onClick={() => setDeleted(user)} className="rl-btn-danger h-7 w-7 px-0" title={t('DeleteUser')} aria-label={`${t('DeleteUser')}: ${user.username}`}>
                                  <Trash2 className="h-3.5 w-3.5" />
                                </button>
                              )
                            )}
                          </div>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          </section>
        )}
      </QueryView>
      {edited && (
        <UserDrawer
          user={edited === 'new' ? null : edited}
          onClose={() => setEdited(null)}
          onSaved={() => {
            notify(t(edited === 'new' ? 'UserCreatedMsg' : 'UserUpdatedMsg'), 'ok');
            setEdited(null);
            query.reload();
          }}
        />
      )}
      <ConfirmModal
        open={deleted !== null}
        danger
        title={t('DeleteUser')}
        message={t('DeleteUserConfirm', { name: deleted?.username ?? '' })}
        confirmLabel={t('Delete')}
        cancelLabel={t('Cancel')}
        onConfirm={() => deleted && void remove(deleted)}
        onCancel={() => setDeleted(null)}
      />
    </>
  );
};

const UserDrawer: React.FC<{ user: DashboardUserDto | null; onClose: () => void; onSaved: () => void }> = ({ user, onClose, onSaved }) => {
  const { t } = usePrefs();
  const known = useQuery<{ services: string[] }>('/api/services');
  const [username, setUsername] = useState(user?.username ?? '');
  const [displayName, setDisplayName] = useState(user?.displayName ?? '');
  const [role, setRole] = useState<DashboardUserRole>(user?.role ?? 'Viewer');
  const [password, setPassword] = useState('');
  const [isActive, setIsActive] = useState(user?.isActive ?? true);
  const [hasAllServices, setHasAllServices] = useState(user ? user.allServicesAccess !== false : !isRestrictedToServices());
  const [services, setServices] = useState<string[]>(user?.allowedServices ?? []);
  const [customService, setCustomService] = useState('');
  const [error, setError] = useState('');
  const [isSaving, setIsSaving] = useState(false);

  const isRoot = user?.isRoot ?? false;
  const isSelf = user !== null && user.id === getBootConfig().currentUser?.id;
  const isSelected = (service: string) => services.some((s) => s.toLowerCase() === service.toLowerCase());
  const choices = Array.from(new Set([...(known.data?.services ?? []), ...services])).sort((a, b) => a.localeCompare(b));
  const addService = () => {
    const name = customService.trim();
    if (name && !isSelected(name)) setServices([...services, name]);
    setCustomService('');
  };

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    const name = username.trim();
    if (!user && !/^[A-Za-z0-9._-]{3,40}$/.test(name)) return setError(t('UsernameRuleHint'));
    if (password ? password.length < MIN_PASSWORD_LENGTH : !user) return setError(t('PasswordMinError'));
    if (!isRoot && !hasAllServices && services.length === 0) return setError(t('SelectAtLeastOneServiceError'));

    setError('');
    setIsSaving(true);
    const access = isRoot ? {} : { allServicesAccess: hasAllServices, allowedServices: hasAllServices ? [] : services };
    const rights = !user ? { username: name, role } : isRoot || isSelf ? {} : { role, isActive };
    try {
      await apiMutate(user ? 'PUT' : 'POST', user ? `/api/users/${encodeURIComponent(user.id)}` : '/api/users', { displayName: displayName.trim() || name, password: password || undefined, ...rights, ...access });
      onSaved();
    } catch (failure) {
      setError(failure instanceof ApiError && failure.status === 409 ? t('UsernameTaken', { name }) : formatApiError(failure, t('RequestFailed')));
      setIsSaving(false);
    }
  };

  return (
    <SlideOverDrawer
      open
      onClose={onClose}
      closeDisabled={isSaving}
      icon={<Users className="h-4 w-4" />}
      title={t(user ? 'EditUser' : 'AddUser')}
      subtitle={user ? `@${user.username}` : undefined}
      footer={
        <div className="flex justify-end gap-2">
          <button type="button" className="rl-btn" onClick={onClose} disabled={isSaving}>
            {t('Cancel')}
          </button>
          <button type="submit" form={FORM_ID} className="rl-btn-primary" disabled={isSaving}>
            {t(isSaving ? 'Saving' : 'Save')}
          </button>
        </div>
      }
    >
      <form id={FORM_ID} onSubmit={(event) => void submit(event)} className="space-y-4" noValidate>
        <FormError message={error} />
        {!user && (
          <Field label={t('Username')} hint={t('UsernameRuleHint')}>
            <input type="text" autoFocus autoComplete="off" spellCheck={false} maxLength={40} value={username} onChange={(event) => setUsername(event.target.value)} className="rl-input h-9 w-full" />
          </Field>
        )}
        <Field label={t('DisplayName')}>
          <input type="text" maxLength={80} value={displayName} onChange={(event) => setDisplayName(event.target.value)} className="rl-input h-9 w-full" />
        </Field>
        <Field label={t('Password')} hint={t(user ? 'PasswordOptionalHint' : 'PasswordHint')}>
          <PasswordInput autoComplete="new-password" maxLength={128} value={password} onChange={(event) => setPassword(event.target.value)} />
        </Field>
        {!isRoot && !isSelf && (
          <FieldGroup label={t('Role')} hint={t(`Role${role}Desc`)}>
            <div className="grid grid-cols-3 gap-1.5">
              {(['Viewer', 'Operator', 'Admin'] as const).map((id) => (
                <button key={id} type="button" aria-pressed={role === id} onClick={() => setRole(id)} className={`rl-btn px-2 ${role === id ? 'border-brand/45 bg-brand-soft text-brand' : ''}`}>
                  <span className="truncate">{t(`Role${id}`)}</span>
                </button>
              ))}
            </div>
          </FieldGroup>
        )}
        {!isRoot && (
          <FieldGroup label={t('ServiceAccessScope')}>
            <div className="space-y-3 rounded-xl border border-borderc-subtle bg-surface-2/50 p-3">
              {!isRestrictedToServices() && (
                <label className="flex items-center gap-2.5 text-xs select-none">
                  <Checkbox checked={hasAllServices} onChange={() => setHasAllServices((v) => !v)} ariaLabel={t('AllServicesAccessLabel')} />
                  {t('AllServicesAccessLabel')}
                </label>
              )}
              {!hasAllServices && (
                <>
                  {choices.length > 0 ? (
                    <div className="flex max-h-40 flex-wrap gap-1.5 overflow-y-auto">
                      {choices.map((service) => (
                        <FilterChip key={service} active={isSelected(service)} onClick={() => setServices(isSelected(service) ? services.filter((s) => s.toLowerCase() !== service.toLowerCase()) : [...services, service])}>
                          {service}
                        </FilterChip>
                      ))}
                    </div>
                  ) : (
                    <p className="text-2xs text-ink-muted">{t('NoServicesDiscoveredYet')}</p>
                  )}
                  <div className={isRestrictedToServices() ? 'hidden' : 'flex gap-2'}>
                    <input
                      type="text"
                      value={customService}
                      onChange={(event) => setCustomService(event.target.value)}
                      onKeyDown={(event) => {
                        if (event.key !== 'Enter') return;
                        event.preventDefault();
                        addService();
                      }}
                      placeholder={t('AddServiceNamePlaceholder')}
                      aria-label={t('AddServiceNamePlaceholder')}
                      className="rl-input flex-1"
                    />
                    <button type="button" onClick={addService} className="rl-btn" disabled={!customService.trim()}>
                      <Plus className="h-3.5 w-3.5" />
                      {t('Add')}
                    </button>
                  </div>
                </>
              )}
            </div>
          </FieldGroup>
        )}
        {isRoot && (
          <p className="flex items-start gap-2 text-2xs leading-relaxed text-ink-muted">
            <Boxes className="mt-px h-3.5 w-3.5 shrink-0" aria-hidden />
            {t('RootProtectedHint')}
          </p>
        )}
        {user && !isRoot && !isSelf && (
          <label className="flex items-center gap-2.5 text-xs select-none">
            <Checkbox checked={isActive} onChange={() => setIsActive((v) => !v)} ariaLabel={t('AccountActive')} />
            {t('AccountActive')}
          </label>
        )}
      </form>
    </SlideOverDrawer>
  );
};

const AuditLog: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams }) => {
  const { t } = usePrefs();
  const [search, setSearch] = useState(params.query ?? '');
  const text = useDebounced(search.trim());
  useEffect(() => {
    if (text !== (params.query ?? '')) setParams({ query: text, page: '' });
  }, [text]);
  const { from, to, range } = globalFilterParams(filters);
  const query = useQuery<PagedResult<AuditEntryDto>>('/api/audit', { from, to, range, query: params.query, action: params.action, page: Number(params.page) || 1, pageSize: Number(params.pageSize) || 50 }, refreshKey);

  return (
    <section className="rl-panel overflow-hidden">
      <div className="flex flex-wrap items-center gap-2 border-b border-borderc-subtle p-3.5">
        <SearchInput value={search} onChange={setSearch} placeholder={t('AuditSearchPlaceholder')} className="min-w-56 flex-1" />
        <SelectDropdown
          clearable
          activeHighlight
          align="end"
          value={params.action ?? ''}
          options={[{ value: '', label: t('AllActions') }, ...AUDIT_ACTIONS.map((action) => ({ value: action, label: t(`Audit_${action}`, action) }))]}
          onChange={(action) => setParams({ action, page: '' })}
          minMenuWidth={260}
          ariaLabel={t('ColAction')}
          className="w-56"
        />
      </div>
      <QueryView query={query} compact>
        {(data) =>
          data.items.length === 0 ? (
            <EmptyState icon={<ClipboardList className="h-5 w-5" />} title={t('NoAuditEntries')} />
          ) : (
            <>
              <div className={`overflow-x-auto transition-opacity ${query.isStale ? 'opacity-50' : ''}`}>
                <table className="rl-table">
                  <thead>
                    <tr>
                      <th>{t('ColDate')}</th>
                      <th>{t('ColUser')}</th>
                      <th>{t('ColAction')}</th>
                      <th>{t('ColTarget')}</th>
                      <th>{t('ColDetails')}</th>
                      <th>{t('ColIp')}</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.items.map((entry) => (
                      <tr key={entry.id}>
                        <td className="whitespace-nowrap text-ink-muted tabular-nums">{formatTimestamp(entry.timestampUtc, false)}</td>
                        <td className="whitespace-nowrap">
                          <div className="font-semibold">{entry.username || '—'}</div>
                          {entry.role && <div className="text-2xs text-ink-muted">{t(`Role${entry.role}`, entry.role)}</div>}
                        </td>
                        <td className="whitespace-nowrap">
                          <span className={`inline-flex items-center gap-1.5 ${entry.success ? '' : 'text-crit-ink'}`}>
                            {entry.success ? <CheckCircle2 className="h-3.5 w-3.5 text-ok-ink" aria-label={t('AuditSuccess')} /> : <XCircle className="h-3.5 w-3.5" aria-label={t('AuditFailed')} />}
                            {t(`Audit_${entry.action}`, entry.action)}
                          </span>
                        </td>
                        <td className="max-w-52 truncate" title={entry.target}>
                          {entry.target || '—'}
                        </td>
                        <td className="w-full max-w-0 min-w-52 truncate text-ink-secondary" title={entry.details}>
                          {auditDetails(t, entry.details)}
                        </td>
                        <td className="font-mono text-2xs whitespace-nowrap text-ink-muted">{entry.ipAddress || '—'}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <Pagination {...data} onChange={(page, size) => setParams({ page: page > 1 ? String(page) : '', pageSize: size === 50 ? '' : String(size) })} />
            </>
          )
        }
      </QueryView>
    </section>
  );
};
