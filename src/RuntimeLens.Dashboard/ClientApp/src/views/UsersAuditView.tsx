import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Boxes,
  CheckCircle2,
  ClipboardList,
  Edit3,
  Eye,
  EyeOff,
  Lock,
  Plus,
  RefreshCw,
  Shield,
  Trash2,
  UserCheck,
  UserX,
  Users,
  XCircle,
} from 'lucide-react';
import type {
  AuditEntryDto,
  DashboardUserDto,
  DashboardUserRole,
  GlobalFilterState,
  PagedResult,
} from '../types';
import {
  apiGet,
  apiMutate,
  formatApiError,
  formatTimestamp,
  getBootConfig,
  globalFilterParams,
  isAbortError,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { Badge, type BadgeTone, ConfirmModal, EmptyState, ErrorState, LoadingState, SearchInput, SlideOverDrawer } from '../components/UiPrimitives';
import { SelectDropdown } from '../components/SelectDropdown';

interface UsersAuditViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

const AUDIT_ACTIONS = [
  'LoginSuccess',
  'LoginFailed',
  'Logout',
  'ProfileUpdated',
  'UserCreated',
  'UserUpdated',
  'UserDeleted',
  'DashboardCreated',
  'DashboardUpdated',
  'DashboardDeleted',
  'PublicShareUpdated',
  'AlertAcknowledged',
  'AlertsCleared',
  'NotificationConfigUpdated',
  'NotificationChannelCreated',
  'NotificationChannelUpdated',
  'NotificationChannelDeleted',
  'NotificationTestSent',
  'TelemetryCleared',
  'ExportTraces',
  'ExportLogs',
];

function roleBadgeTone(role: string): BadgeTone {
  const r = (role || '').toLowerCase();
  if (r === 'admin') return 'purple';
  if (r === 'operator') return 'info';
  return 'neutral';
}

function actionBadgeTone(action: string, success: boolean): BadgeTone {
  if (!success) return 'error';
  if (
    action === 'LoginSuccess' ||
    action === 'UserCreated' ||
    action === 'DashboardCreated' ||
    action === 'NotificationChannelCreated'
  )
    return 'ok';
  if (
    action === 'UserDeleted' ||
    action === 'DashboardDeleted' ||
    action === 'NotificationChannelDeleted' ||
    action === 'TelemetryCleared' ||
    action === 'AlertsCleared'
  )
    return 'warn';
  if (action === 'Logout') return 'neutral';
  return 'info';
}

export const UsersAuditView: React.FC<UsersAuditViewProps> = ({
  filters,
  refreshTick,
  onNotify,
}) => {
  const { t } = usePrefs();
  const cfg = getBootConfig();
  const currentUser = cfg.currentUser ?? null;

  const [activeTab, setActiveTab] = useState<'users' | 'audit'>('users');

  // Users state
  const [users, setUsers] = useState<DashboardUserDto[]>([]);
  const [usersLoading, setUsersLoading] = useState(true);
  const [usersError, setUsersError] = useState<string | null>(null);

  // User modal state
  const [modalOpen, setModalOpen] = useState(false);
  const [editingUser, setEditingUser] = useState<DashboardUserDto | null>(null);
  const [formUsername, setFormUsername] = useState('');
  const [formDisplayName, setFormDisplayName] = useState('');
  const [formRole, setFormRole] = useState<DashboardUserRole>('Viewer');
  const [formPassword, setFormPassword] = useState('');
  const [formActive, setFormActive] = useState(true);
  const [formAllServices, setFormAllServices] = useState(true);
  const [formAllowedServices, setFormAllowedServices] = useState<string[]>([]);
  const [customServiceInput, setCustomServiceInput] = useState('');
  const [availableServices, setAvailableServices] = useState<string[]>([]);
  const [showPassword, setShowPassword] = useState(false);
  const [formError, setFormError] = useState('');
  const [saving, setSaving] = useState(false);

  const [deleteTarget, setDeleteTarget] = useState<DashboardUserDto | null>(null);

  // Audit Log state
  const [auditResult, setAuditResult] = useState<PagedResult<AuditEntryDto> | null>(null);
  const [auditLoading, setAuditLoading] = useState(false);
  const [auditError, setAuditError] = useState<string | null>(null);
  const [auditSearch, setAuditSearch] = useState('');
  const [auditAction, setAuditAction] = useState('');
  const [auditPage, setAuditPage] = useState(1);

  const roleOptions = useMemo(
    () => [
      { value: 'Viewer', label: t('RoleViewer'), description: t('RoleViewerDesc') },
      { value: 'Operator', label: t('RoleOperator'), description: t('RoleOperatorDesc') },
      { value: 'Admin', label: t('RoleAdmin'), description: t('RoleAdminDesc') },
    ],
    [t]
  );

  const actionOptions = useMemo(
    () => [
      { value: '', label: t('AllActions') },
      ...AUDIT_ACTIONS.map((a) => ({ value: a, label: a })),
    ],
    [t]
  );

  const loadUsers = useCallback(async (signal?: AbortSignal) => {
    setUsersLoading(true);
    try {
      const [list, svcRes] = await Promise.all([
        apiGet<DashboardUserDto[]>('/api/users', undefined, signal),
        apiGet<{ services: string[] }>('/api/services', undefined, signal).catch(() => ({ services: [] })),
      ]);
      setUsers(list);
      setAvailableServices(svcRes.services ?? []);
      setUsersError(null);
    } catch (e) {
      if (!signal?.aborted && !isAbortError(e)) {
        const msg = formatApiError(e, 'Failed to load users');
        setUsersError(msg);
        onNotify(msg, 'error');
      }
    } finally {
      if (!signal?.aborted) setUsersLoading(false);
    }
  }, [onNotify]);

  const loadAudit = useCallback(
    async (signal?: AbortSignal) => {
      setAuditLoading(true);
      try {
        const params: Record<string, string | number> = {
          ...globalFilterParams(filters),
          page: auditPage,
          pageSize: 30,
        };
        if (auditSearch.trim()) params.query = auditSearch.trim();
        if (auditAction) params.action = auditAction;
        const res = await apiGet<PagedResult<AuditEntryDto>>('/api/audit', params, signal);
        setAuditResult(res);
        setAuditError(null);
      } catch (e) {
        if (!signal?.aborted && !isAbortError(e)) {
          const msg = formatApiError(e, 'Failed to load audit log');
          setAuditError(msg);
          onNotify(msg, 'error');
        }
      } finally {
        if (!signal?.aborted) setAuditLoading(false);
      }
    },
    [filters, auditPage, auditSearch, auditAction, onNotify]
  );

  useEffect(() => {
    const ctrl = new AbortController();
    void loadUsers(ctrl.signal);
    return () => ctrl.abort();
  }, [loadUsers, refreshTick]);

  useEffect(() => {
    if (activeTab !== 'audit') return;
    const ctrl = new AbortController();
    void loadAudit(ctrl.signal);
    return () => ctrl.abort();
  }, [activeTab, loadAudit, refreshTick]);

  const openCreateModal = () => {
    setEditingUser(null);
    setFormUsername('');
    setFormDisplayName('');
    setFormRole('Viewer');
    setFormPassword('');
    setFormActive(true);
    setFormAllServices(true);
    setFormAllowedServices([]);
    setCustomServiceInput('');
    setShowPassword(false);
    setFormError('');
    setModalOpen(true);
  };

  const openEditModal = (u: DashboardUserDto) => {
    setEditingUser(u);
    setFormUsername(u.username);
    setFormDisplayName(u.displayName);
    setFormRole(u.role);
    setFormPassword('');
    setFormActive(u.isActive);
    setFormAllServices(u.isRoot || u.allServicesAccess !== false);
    setFormAllowedServices(u.isRoot ? [] : [...(u.allowedServices ?? [])]);
    setCustomServiceInput('');
    setShowPassword(false);
    setFormError('');
    setModalOpen(true);
  };

  const toggleAllowedService = (svc: string) => {
    setFormAllowedServices((prev) =>
      prev.some((s) => s.toLowerCase() === svc.toLowerCase())
        ? prev.filter((s) => s.toLowerCase() !== svc.toLowerCase())
        : [...prev, svc]
    );
  };

  const addCustomAllowedService = () => {
    const trimmed = customServiceInput.trim();
    if (!trimmed) return;
    if (!formAllowedServices.some((s) => s.toLowerCase() === trimmed.toLowerCase())) {
      setFormAllowedServices((prev) => [...prev, trimmed]);
    }
    setCustomServiceInput('');
  };

  const serviceChoices = useMemo(() => {
    const set = new Set<string>(availableServices);
    formAllowedServices.forEach((s) => set.add(s));
    return Array.from(set).sort((a, b) => a.localeCompare(b));
  }, [availableServices, formAllowedServices]);

  const handleSaveUser = async (e: React.FormEvent) => {
    e.preventDefault();
    if (saving) return;

    setFormError('');

    if (!editingUser) {
      if (!formUsername.trim()) {
        setFormError(t('UsernameRuleHint'));
        return;
      }
      if (formPassword.length < 8) {
        setFormError(t('PasswordMinError'));
        return;
      }
    } else if (formPassword.length > 0 && formPassword.length < 8) {
      setFormError(t('PasswordMinError'));
      return;
    }

    if (!editingUser?.isRoot && !formAllServices && formAllowedServices.length === 0) {
      setFormError(t('SelectAtLeastOneServiceError'));
      return;
    }

    setSaving(true);
    try {
      if (!editingUser) {
        await apiMutate<DashboardUserDto>('POST', '/api/users', {
          username: formUsername.trim(),
          displayName: formDisplayName.trim() || formUsername.trim(),
          password: formPassword,
          role: formRole,
          allServicesAccess: formAllServices,
          allowedServices: formAllServices ? [] : formAllowedServices,
        });
        onNotify(t('UserCreatedMsg'), 'ok');
      } else {
        const body: Record<string, unknown> = {
          displayName: formDisplayName.trim() || editingUser.username,
        };
        if (!editingUser.isRoot && editingUser.id !== currentUser?.id) {
          body.role = formRole;
          body.isActive = formActive;
        }
        if (!editingUser.isRoot) {
          body.allServicesAccess = formAllServices;
          body.allowedServices = formAllServices ? [] : formAllowedServices;
        }
        if (formPassword.length > 0) {
          body.password = formPassword;
        }
        await apiMutate<DashboardUserDto>('PUT', `/api/users/${encodeURIComponent(editingUser.id)}`, body);
        onNotify(t('UserUpdatedMsg'), 'ok');
      }

      setModalOpen(false);
      await loadUsers();
      if (activeTab === 'audit') {
        await loadAudit();
      }
    } catch (err) {
      setFormError(err instanceof Error ? err.message : 'Save failed');
    } finally {
      setSaving(false);
    }
  };

  const handleConfirmDelete = async () => {
    if (!deleteTarget) return;
    const target = deleteTarget;
    setDeleteTarget(null);
    try {
      await apiMutate('DELETE', `/api/users/${encodeURIComponent(target.id)}`);
      onNotify(t('UserDeletedMsg'), 'info');
      await loadUsers();
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Delete failed', 'error');
    }
  };

  const isEditingSelfOrRoot = Boolean(
    editingUser && (editingUser.isRoot || editingUser.id === currentUser?.id)
  );

  return (
    <div className="space-y-4">
      {/* Top Tab Bar + Action Header */}
      <div className="rl-panel p-4 flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap items-center gap-3 min-w-0">
          <div className="inline-flex rounded-xl border border-borderc-subtle bg-surface-2 p-1">
            <button
              type="button"
              onClick={() => setActiveTab('users')}
              className={`inline-flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-semibold transition-all ${activeTab === 'users'
                ? 'bg-surface-1 text-brand shadow-sm border border-borderc-subtle'
                : 'text-ink-secondary hover:text-ink-primary'
                }`}
            >
              <Users className="h-3.5 w-3.5" />
              {t('UsersTab')}
              <span className="ms-1 rounded-full bg-surface-2 px-1.5 py-0.5 text-[10px] font-bold tabular-nums text-ink-muted">
                {users.length}
              </span>
            </button>

            <button
              type="button"
              onClick={() => {
                setActiveTab('audit');
                setAuditPage(1);
              }}
              className={`inline-flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-semibold transition-all ${activeTab === 'audit'
                ? 'bg-surface-1 text-brand shadow-sm border border-borderc-subtle'
                : 'text-ink-secondary hover:text-ink-primary'
                }`}
            >
              <ClipboardList className="h-3.5 w-3.5" />
              {t('AuditTab')}
            </button>
          </div>

          <p className="hidden md:block text-xs text-ink-muted truncate">
            {activeTab === 'users' ? t('UsersSubtitle') : t('AuditSubtitle')}
          </p>
        </div>

        <div className="flex items-center gap-2">
          {activeTab === 'users' && (
            <button type="button" onClick={openCreateModal} className="rl-btn-primary">
              <Plus className="h-3.5 w-3.5" />
              {t('AddUser')}
            </button>
          )}
          <button
            type="button"
            onClick={() => (activeTab === 'users' ? void loadUsers() : void loadAudit())}
            className="rl-btn h-8 w-8 px-0"
            title={t('Refresh')}
          >
            <RefreshCw className={`h-3.5 w-3.5 ${usersLoading || auditLoading ? 'animate-spin text-brand' : ''}`} />
          </button>
        </div>
      </div>

      {/* TAB 1: USERS */}
      {activeTab === 'users' && (
        <div className="rl-panel overflow-hidden">
          {usersError && users.length === 0 ? (
            <ErrorState error={usersError} onRetry={() => void loadUsers()} />
          ) : usersLoading && users.length === 0 ? (
            <LoadingState />
          ) : users.length === 0 ? (
            <EmptyState icon={<Users className="h-5 w-5" />} title={t('NoUsersFound')} />
          ) : (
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
                    <th className="text-end">&nbsp;</th>
                  </tr>
                </thead>
                <tbody>
                  {users.map((u) => {
                    const isSelf = currentUser?.id === u.id;
                    const canEdit = !u.isRoot || Boolean(currentUser?.isRoot);
                    const canDelete = !u.isRoot && !isSelf;

                    return (
                      <tr key={u.id}>
                        <td>
                          <div className="flex items-center gap-2.5">
                            <div className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-borderc-subtle bg-surface-2 text-xs font-bold uppercase text-ink-secondary">
                              {u.username.slice(0, 2)}
                            </div>
                            <div className="min-w-0">
                              <div className="flex items-center gap-1.5">
                                <span className="font-semibold text-ink-primary">{u.username}</span>
                                {u.isRoot && (
                                  <Badge tone="warn" className="text-[10px] py-0 px-1.5 font-bold">
                                    {t('RootBadge')}
                                  </Badge>
                                )}
                              </div>
                              {u.displayName && u.displayName !== u.username && (
                                <div className="text-[11px] text-ink-muted truncate">{u.displayName}</div>
                              )}
                            </div>
                          </div>
                        </td>
                        <td>
                          <Badge tone={roleBadgeTone(u.role)}>
                            <Shield className="h-3 w-3" />
                            {u.role === 'Admin'
                              ? t('RoleAdmin')
                              : u.role === 'Operator'
                                ? t('RoleOperator')
                                : t('RoleViewer')}
                          </Badge>
                        </td>
                        <td>
                          {u.isRoot || u.allServicesAccess !== false ? (
                            <Badge tone="ok">
                              <Boxes className="h-3 w-3" />
                              {t('AllServices')}
                            </Badge>
                          ) : (
                            <div
                              className="flex flex-wrap items-center gap-1 max-w-[220px]"
                              title={(u.allowedServices ?? []).join(', ')}
                            >
                              {(u.allowedServices ?? []).slice(0, 2).map((svc) => (
                                <span
                                  key={svc}
                                  className="inline-flex items-center rounded border border-brand/30 bg-brand-soft px-1.5 py-0.5 font-mono text-[10px] font-medium text-brand truncate max-w-[110px]"
                                >
                                  {svc}
                                </span>
                              ))}
                              {(u.allowedServices ?? []).length > 2 && (
                                <span className="rounded bg-surface-2 px-1.5 py-0.5 text-[10px] font-semibold text-ink-muted">
                                  +{(u.allowedServices ?? []).length - 2}
                                </span>
                              )}
                            </div>
                          )}
                        </td>
                        <td>
                          <Badge tone={u.isActive ? 'ok' : 'error'}>
                            {u.isActive ? (
                              <>
                                <UserCheck className="h-3 w-3" />
                                {t('StatusActive')}
                              </>
                            ) : (
                              <>
                                <UserX className="h-3 w-3" />
                                {t('StatusDisabled')}
                              </>
                            )}
                          </Badge>
                        </td>
                        <td className="font-mono text-[11px] text-ink-secondary tabular-nums whitespace-nowrap">
                          {u.lastLoginAtUtc ? formatTimestamp(u.lastLoginAtUtc) : t('Never')}
                        </td>
                        <td className="font-mono text-[11px] text-ink-muted tabular-nums whitespace-nowrap">
                          {formatTimestamp(u.createdAtUtc)}
                        </td>
                        <td>
                          <div className="flex items-center justify-end gap-1.5">
                            {canEdit && (
                              <button
                                type="button"
                                onClick={() => openEditModal(u)}
                                className="rl-btn h-7 px-2 text-[11px]"
                                title={t('EditUser')}
                              >
                                <Edit3 className="h-3 w-3" />
                                <span className="hidden sm:inline">{t('EditUser')}</span>
                              </button>
                            )}
                            {canDelete ? (
                              <button
                                type="button"
                                onClick={() => setDeleteTarget(u)}
                                className="rl-btn-danger h-7 w-7 px-0"
                                title={t('DeleteUser')}
                                aria-label={t('DeleteUser')}
                              >
                                <Trash2 className="h-3.5 w-3.5" />
                              </button>
                            ) : u.isRoot ? (
                              <span
                                className="inline-flex h-7 w-7 items-center justify-center rounded-lg border border-borderc-subtle bg-surface-2/60 text-ink-muted"
                                title={t('RootProtectedHint')}
                              >
                                <Lock className="h-3.5 w-3.5" />
                              </span>
                            ) : null}
                          </div>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}

      {/* TAB 2: AUDIT LOG */}
      {activeTab === 'audit' && (
        <div className="space-y-3">
          {/* Filter Bar */}
          <div className="rl-panel p-3 flex flex-wrap items-center gap-2.5">
            <SearchInput
              value={auditSearch}
              onChange={(v) => {
                setAuditSearch(v);
                setAuditPage(1);
              }}
              placeholder={t('AuditSearchPlaceholder')}
              className="flex-1 min-w-[220px]"
            />
            <SelectDropdown
              size="md"
              value={auditAction}
              options={actionOptions}
              onChange={(v) => {
                setAuditAction(v);
                setAuditPage(1);
              }}
              minMenuWidth={200}
              ariaLabel={t('ColAction')}
            />
          </div>

          {/* Audit Table */}
          <div className="rl-panel overflow-hidden">
            {auditError && !auditResult ? (
              <ErrorState error={auditError} onRetry={() => void loadAudit()} />
            ) : auditLoading && !auditResult ? (
              <LoadingState />
            ) : !auditResult || auditResult.items.length === 0 ? (
              <EmptyState icon={<ClipboardList className="h-5 w-5" />} title={t('NoAuditEntries')} />
            ) : (
              <>
                <div className="overflow-x-auto">
                  <table className="rl-table">
                    <thead>
                      <tr>
                        <th>{t('ColDate')}</th>
                        <th>{t('ColUser')}</th>
                        <th>{t('ColRole')}</th>
                        <th>{t('ColAction')}</th>
                        <th>{t('ColTarget')}</th>
                        <th>{t('ColDetails')}</th>
                        <th>{t('ColIp')}</th>
                        <th>{t('ColStatus')}</th>
                      </tr>
                    </thead>
                    <tbody>
                      {auditResult.items.map((entry) => (
                        <tr key={entry.id}>
                          <td className="font-mono text-[11px] text-ink-secondary tabular-nums whitespace-nowrap">
                            {formatTimestamp(entry.timestampUtc)}
                          </td>
                          <td className="font-semibold text-ink-primary whitespace-nowrap">
                            {entry.username || '—'}
                          </td>
                          <td>
                            {entry.role ? (
                              <Badge tone={roleBadgeTone(entry.role)}>{entry.role}</Badge>
                            ) : (
                              <span className="text-ink-muted">—</span>
                            )}
                          </td>
                          <td>
                            <Badge tone={actionBadgeTone(entry.action, entry.success)}>{entry.action}</Badge>
                          </td>
                          <td className="max-w-[180px] truncate font-mono text-[11px] text-ink-primary" title={entry.target}>
                            {entry.target || '—'}
                          </td>
                          <td className="max-w-[280px] truncate text-xs text-ink-secondary" title={entry.details}>
                            {entry.details || '—'}
                          </td>
                          <td className="font-mono text-[11px] text-ink-muted whitespace-nowrap">
                            {entry.ipAddress || '—'}
                          </td>
                          <td>
                            <Badge tone={entry.success ? 'ok' : 'error'}>
                              {entry.success ? (
                                <>
                                  <CheckCircle2 className="h-3 w-3" />
                                  {t('AuditSuccess')}
                                </>
                              ) : (
                                <>
                                  <XCircle className="h-3 w-3" />
                                  {t('AuditFailed')}
                                </>
                              )}
                            </Badge>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>

                {/* Pagination Footer */}
                <div className="flex flex-wrap items-center justify-between gap-2 border-t border-borderc-subtle bg-surface-2/40 px-4 py-2.5 text-xs text-ink-secondary">
                  <div className="tabular-nums">
                    {t('Showing')}{' '}
                    <span className="font-semibold text-ink-primary">
                      {(auditResult.page - 1) * auditResult.pageSize + 1}
                    </span>{' '}
                    {t('To')}{' '}
                    <span className="font-semibold text-ink-primary">
                      {Math.min(auditResult.page * auditResult.pageSize, auditResult.totalCount)}
                    </span>{' '}
                    {t('Of')}{' '}
                    <span className="font-semibold text-ink-primary">{auditResult.totalCount}</span>{' '}
                    {t('Entries')}
                  </div>
                  <div className="flex items-center gap-1.5">
                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px]"
                      disabled={auditResult.page <= 1}
                      onClick={() => setAuditPage((p) => Math.max(1, p - 1))}
                    >
                      {t('Prev')}
                    </button>
                    <span className="px-2 text-[11px] font-medium tabular-nums">
                      {t('Page')} {auditResult.page} {t('Of')} {Math.max(1, auditResult.totalPages)}
                    </span>
                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px]"
                      disabled={auditResult.page >= auditResult.totalPages}
                      onClick={() => setAuditPage((p) => p + 1)}
                    >
                      {t('Next')}
                    </button>
                  </div>
                </div>
              </>
            )}
          </div>
        </div>
      )}

      {/* Create / Edit User Right Slide-Over Drawer */}
      <SlideOverDrawer
        open={modalOpen}
        onClose={() => setModalOpen(false)}
        closeDisabled={saving}
        size="md"
        icon={<Users className="h-4 w-4" />}
        title={editingUser ? t('EditUser') : t('AddUser')}
        subtitle={editingUser ? `@${editingUser.username}` : t('UsersSubtitle')}
        footer={
          <div className="flex justify-end gap-2">
            <button
              type="button"
              className="rl-btn h-8 px-3 text-xs"
              onClick={() => setModalOpen(false)}
              disabled={saving}
            >
              {t('Cancel')}
            </button>
            <button
              type="submit"
              form="rl-user-drawer-form"
              className="rl-btn-primary h-8 px-4 text-xs"
              disabled={saving}
            >
              {t('Save')}
            </button>
          </div>
        }
      >
        {formError && (
          <div className="mb-3 rounded-lg border border-rose-500/35 bg-rose-500/10 px-3 py-2 text-xs text-rose-700 dark:text-rose-300">
            {formError}
          </div>
        )}

        <form id="rl-user-drawer-form" onSubmit={handleSaveUser} className="space-y-4">
          <div>
            <label className="mb-1 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('Username')}
            </label>
            <input
              type="text"
              disabled={Boolean(editingUser) || saving}
              value={formUsername}
              onChange={(e) => setFormUsername(e.target.value)}
              placeholder={t('UsernamePlaceholder')}
              className="rl-input h-9 w-full disabled:opacity-60"
            />
            {!editingUser && (
              <p className="mt-1 text-[11px] text-ink-muted">{t('UsernameRuleHint')}</p>
            )}
          </div>

          <div>
            <label className="mb-1 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('DisplayName')}
            </label>
            <input
              type="text"
              disabled={saving}
              value={formDisplayName}
              onChange={(e) => setFormDisplayName(e.target.value)}
              className="rl-input h-9 w-full"
            />
          </div>

          <div>
            <label className="mb-1 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('Role')}
            </label>
            {isEditingSelfOrRoot ? (
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2 px-3 py-2 text-xs text-ink-secondary">
                <span className="font-semibold text-ink-primary">{t('RoleAdmin')}</span>
                <span className="text-[11px] text-ink-muted">{t('RootProtectedHint')}</span>
              </div>
            ) : (
              <SelectDropdown
                size="md"
                searchable={false}
                value={formRole}
                options={roleOptions}
                onChange={(v) => setFormRole(v as DashboardUserRole)}
                className="w-full"
                minMenuWidth={320}
              />
            )}
          </div>

          {/* Service Access Scope Authorization */}
          <div>
            <label className="mb-1.5 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('ServiceAccessScope')}
            </label>
            {editingUser?.isRoot ? (
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2 px-3 py-2 text-xs text-ink-secondary">
                <span className="inline-flex items-center gap-1.5 font-semibold text-emerald-600 dark:text-emerald-400">
                  <Boxes className="h-3.5 w-3.5" />
                  {t('AllServices')}
                </span>
                <span className="text-[11px] text-ink-muted">{t('RootProtectedHint')}</span>
              </div>
            ) : (
              <div className="space-y-2.5 rounded-xl border border-borderc-subtle bg-surface-2/50 p-3">
                <div className="grid grid-cols-2 gap-1.5 rounded-lg border border-borderc-subtle bg-surface-1 p-1">
                  <button
                    type="button"
                    onClick={() => setFormAllServices(true)}
                    className={`rounded-md px-2.5 py-1.5 text-xs font-semibold transition-all ${formAllServices
                      ? 'bg-brand text-white shadow-sm'
                      : 'text-ink-secondary hover:text-ink-primary'
                      }`}
                  >
                    {t('AllServicesAccessLabel')}
                  </button>
                  <button
                    type="button"
                    onClick={() => setFormAllServices(false)}
                    className={`rounded-md px-2.5 py-1.5 text-xs font-semibold transition-all ${!formAllServices
                      ? 'bg-brand text-white shadow-sm'
                      : 'text-ink-secondary hover:text-ink-primary'
                      }`}
                  >
                    {t('SelectedServicesOnly')}
                  </button>
                </div>

                {!formAllServices && (
                  <div className="space-y-2">
                    {serviceChoices.length > 0 ? (
                      <div className="flex max-h-32 flex-wrap gap-1.5 overflow-y-auto">
                        {serviceChoices.map((svc) => {
                          const checked = formAllowedServices.some(
                            (s) => s.toLowerCase() === svc.toLowerCase()
                          );
                          return (
                            <button
                              key={svc}
                              type="button"
                              onClick={() => toggleAllowedService(svc)}
                              className={`inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1 font-mono text-[11px] transition-all ${checked
                                ? 'border-brand bg-brand-soft font-semibold text-brand'
                                : 'border-borderc-subtle bg-surface-1 text-ink-secondary hover:border-borderc-strong'
                                }`}
                            >
                              <span
                                className={`h-2 w-2 rounded-full ${checked ? 'bg-brand' : 'bg-surface-3 border border-borderc-strong'
                                  }`}
                              />
                              {svc}
                            </button>
                          );
                        })}
                      </div>
                    ) : (
                      <p className="text-[11px] text-ink-muted">{t('NoServicesDiscoveredYet')}</p>
                    )}

                    <div className="flex items-center gap-2">
                      <input
                        type="text"
                        disabled={saving}
                        value={customServiceInput}
                        onChange={(e) => setCustomServiceInput(e.target.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') {
                            e.preventDefault();
                            addCustomAllowedService();
                          }
                        }}
                        placeholder={t('AddServiceNamePlaceholder')}
                        className="rl-input h-8 flex-1 font-mono text-[11px]"
                      />
                      <button
                        type="button"
                        onClick={addCustomAllowedService}
                        className="rl-btn h-8 px-2.5 text-[11px]"
                      >
                        <Plus className="h-3 w-3" />
                        {t('Add')}
                      </button>
                    </div>
                  </div>
                )}
              </div>
            )}
          </div>

          <div>
            <label className="mb-1 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('Password')}
            </label>
            <div className="relative flex items-center">
              <input
                type={showPassword ? 'text' : 'password'}
                disabled={saving}
                value={formPassword}
                onChange={(e) => setFormPassword(e.target.value)}
                placeholder={editingUser ? t('PasswordOptionalHint') : t('PasswordHint')}
                className="rl-input h-9 w-full pe-9"
              />
              <button
                type="button"
                tabIndex={-1}
                onClick={() => setShowPassword((prev) => !prev)}
                className="absolute end-2 rounded p-1 text-ink-muted hover:text-ink-primary"
                aria-label={showPassword ? t('HidePassword') : t('ShowPassword')}
              >
                {showPassword ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
              </button>
            </div>
          </div>

          {editingUser && !isEditingSelfOrRoot && (
            <label className="flex cursor-pointer items-center justify-between rounded-xl border border-borderc-subtle bg-surface-2/70 px-3.5 py-2.5">
              <span className="text-xs font-medium text-ink-primary">{t('AccountActive')}</span>
              <button
                type="button"
                role="switch"
                aria-checked={formActive}
                onClick={() => setFormActive((prev) => !prev)}
                className={`relative inline-flex h-5 w-9 shrink-0 items-center rounded-full transition-colors ${formActive ? 'bg-emerald-500' : 'bg-surface-3 border border-borderc-strong'
                  }`}
              >
                <span
                  className={`inline-block h-3.5 w-3.5 rounded-full bg-white shadow transition-transform ${formActive
                    ? 'translate-x-[18px] rtl:-translate-x-[18px]'
                    : 'translate-x-0.5 rtl:-translate-x-0.5'
                    }`}
                />
              </button>
            </label>
          )}

        </form>
      </SlideOverDrawer>

      {/* Delete User Confirm Modal */}
      <ConfirmModal
        open={Boolean(deleteTarget)}
        title={t('DeleteUser')}
        message={deleteTarget ? `${deleteTarget.username} — ${t('DeleteUserConfirm')}` : ''}
        confirmLabel={t('DeleteUser')}
        cancelLabel={t('Cancel')}
        danger
        onConfirm={handleConfirmDelete}
        onCancel={() => setDeleteTarget(null)}
      />
    </div>
  );
};
