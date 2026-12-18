CREATE TABLE schema_migrations (
    version      INTEGER PRIMARY KEY CHECK (version >= 1),
    applied_at   TEXT NOT NULL,
    checksum     TEXT NOT NULL CHECK (length(checksum) = 64 AND checksum NOT GLOB '*[^0-9a-f]*'),
    app_version  TEXT NOT NULL DEFAULT ''
);

-- 2. 本机设备（单行；id = 本机 DeviceId，UUID v7/v4 小写 36 字符）
CREATE TABLE local_device (
    id           TEXT PRIMARY KEY CHECK (length(id) = 36),
    name         TEXT NOT NULL CHECK (length(name) BETWEEN 1 AND 64),
    platform     TEXT NOT NULL CHECK (platform IN ('windows', 'macos')),
    os_version   TEXT NOT NULL,
    app_version  TEXT NOT NULL,
    created_at   TEXT NOT NULL,
    updated_at   TEXT NOT NULL
);

CREATE TRIGGER trg_local_device_single_row
BEFORE INSERT ON local_device
WHEN (SELECT COUNT(*) FROM local_device) >= 1
BEGIN
    SELECT RAISE(ABORT, 'local_device allows exactly one row');
END;

CREATE TRIGGER trg_local_device_immutable_id
BEFORE UPDATE OF id ON local_device
WHEN NEW.id <> OLD.id
BEGIN
    SELECT RAISE(ABORT, 'local_device.id is immutable; use reset');
END;

CREATE TRIGGER trg_local_device_no_delete
BEFORE DELETE ON local_device
BEGIN
    SELECT RAISE(ABORT, 'local_device row cannot be deleted; use reset');
END;

-- 3. 可信对端（含撤销墓碑；cert_fingerprint 为 64 位小写 hex）
CREATE TABLE trusted_peers (
    device_id            TEXT PRIMARY KEY CHECK (length(device_id) = 36),
    display_name         TEXT NOT NULL CHECK (length(display_name) BETWEEN 1 AND 64),
    platform             TEXT NOT NULL CHECK (platform IN ('windows', 'macos')),
    app_version          TEXT NOT NULL DEFAULT '',
    cert_fingerprint     TEXT NOT NULL UNIQUE
                         CHECK (length(cert_fingerprint) = 64 AND cert_fingerprint NOT GLOB '*[^0-9a-f]*'),
    cert_pem             TEXT NOT NULL,
    public_key_pem       TEXT NOT NULL,
    first_paired_at      TEXT NOT NULL,
    last_seen_at         TEXT,
    last_address         TEXT,
    last_port            INTEGER CHECK (last_port IS NULL OR last_port BETWEEN 1 AND 65535),
    allow_input          INTEGER NOT NULL DEFAULT 1 CHECK (allow_input IN (0, 1)),
    allow_clipboard      INTEGER NOT NULL DEFAULT 1 CHECK (allow_clipboard IN (0, 1)),
    allow_files          INTEGER NOT NULL DEFAULT 1 CHECK (allow_files IN (0, 1)),
    auto_accept_files    INTEGER NOT NULL DEFAULT 0 CHECK (auto_accept_files IN (0, 1)),
    is_revoked           INTEGER NOT NULL DEFAULT 0 CHECK (is_revoked IN (0, 1)),
    revoked_at           TEXT,
    notes                TEXT NOT NULL DEFAULT '',
    updated_at           TEXT NOT NULL,
    CHECK ((is_revoked = 0 AND revoked_at IS NULL) OR (is_revoked = 1 AND revoked_at IS NOT NULL))
);

CREATE INDEX idx_trusted_peers_revoked ON trusted_peers (is_revoked, last_seen_at);

-- 4. 设备显示器缓存（device_id 可为 local_device.id 或 trusted_peers.device_id；逻辑引用）
CREATE TABLE device_displays (
    device_id    TEXT NOT NULL CHECK (length(device_id) = 36),
    display_id   TEXT NOT NULL CHECK (length(display_id) BETWEEN 1 AND 64),
    name         TEXT NOT NULL DEFAULT '',
    width_px     INTEGER NOT NULL CHECK (width_px > 0),
    height_px    INTEGER NOT NULL CHECK (height_px > 0),
    scale        REAL NOT NULL CHECK (scale > 0),
    rotation     INTEGER NOT NULL DEFAULT 0 CHECK (rotation IN (0, 90, 180, 270)),
    os_x         REAL NOT NULL DEFAULT 0,
    os_y         REAL NOT NULL DEFAULT 0,
    is_primary   INTEGER NOT NULL DEFAULT 0 CHECK (is_primary IN (0, 1)),
    updated_at   TEXT NOT NULL,
    PRIMARY KEY (device_id, display_id)
);

-- 5. 共享拓扑布局（单行，id=1；无行=revision 0 + 默认 settings + 空 placements）
CREATE TABLE topology_layouts (
    id               INTEGER PRIMARY KEY CHECK (id = 1),
    group_id         TEXT NOT NULL,
    group_epoch      INTEGER NOT NULL CHECK (group_epoch > 0),
    revision         INTEGER NOT NULL DEFAULT 0 CHECK (revision >= 0),
    updated_by       TEXT CHECK (updated_by IS NULL OR length(updated_by) = 36),
    updated_at       TEXT NOT NULL,
    hash             TEXT NOT NULL CHECK (length(hash) = 64 AND hash NOT GLOB '*[^0-9a-f]*'),
    settings_json    TEXT NOT NULL CHECK (json_valid(settings_json) AND json_type(settings_json) = 'object'),
    placements_json  TEXT NOT NULL CHECK (json_valid(placements_json) AND json_type(placements_json) = 'array')
);

CREATE TRIGGER trg_topology_revision_non_decreasing
BEFORE UPDATE ON topology_layouts
WHEN NEW.group_id = OLD.group_id AND (NEW.group_epoch < OLD.group_epoch OR (NEW.group_epoch = OLD.group_epoch AND NEW.revision < OLD.revision))
BEGIN
    SELECT RAISE(ABORT, 'topology revision must not decrease');
END;

-- 6. 输入会话历史（运行态以内存为准；不存按键状态/输入内容）
CREATE TABLE input_sessions (
    id                         TEXT PRIMARY KEY CHECK (length(id) = 36),
    input_source_device_id     TEXT NOT NULL CHECK (length(input_source_device_id) = 36),
    active_target_device_id    TEXT NOT NULL CHECK (length(active_target_device_id) = 36),
    state                      TEXT NOT NULL CHECK (state IN
                               ('Idle', 'Requesting', 'Active', 'SwitchingTarget', 'Recovering', 'Closed', 'Error')),
    session_epoch              INTEGER NOT NULL DEFAULT 0 CHECK (session_epoch >= 0),
    last_sequence              INTEGER NOT NULL DEFAULT 0 CHECK (last_sequence >= 0),
    started_at                 TEXT NOT NULL,
    last_activity_at           TEXT NOT NULL,
    ended_at                   TEXT,
    end_reason                 TEXT CHECK (end_reason IS NULL OR end_reason IN (
                               'target_switch', 'source_preempted', 'lease_expired', 'session_expired',
                               'local_preempt', 'target_offline', 'coordinator_change',
                               'trust_revoked', 'local_lock', 'local_suspend', 'app_exit', 'mapping_changed',
                               'resync_failed', 'resync_timeout', 'target_permission_denied', 'shutdown',
                               'switch_timeout', 'peer_offline', 'internal_error', 'return_local',
                               'interrupted')),
    coordinator_device_id      TEXT CHECK (coordinator_device_id IS NULL OR length(coordinator_device_id) = 36),
    group_epoch           INTEGER NOT NULL DEFAULT 0 CHECK (group_epoch >= 0),
    target_epoch               INTEGER NOT NULL DEFAULT 0 CHECK (target_epoch >= 0),
    keyboard_source_device_id  TEXT NOT NULL CHECK (length(keyboard_source_device_id) = 36),
    mouse_source_device_id     TEXT NOT NULL CHECK (length(mouse_source_device_id) = 36),
    lease_expire_at            TEXT,
    CHECK (
        (state IN ('Closed', 'Error') AND ended_at IS NOT NULL AND end_reason IS NOT NULL)
        OR (state NOT IN ('Closed', 'Error') AND ended_at IS NULL AND end_reason IS NULL)
    )
);

CREATE INDEX idx_input_sessions_started_at ON input_sessions (started_at);
CREATE INDEX idx_input_sessions_ended_at ON input_sessions (ended_at);
CREATE INDEX idx_input_sessions_source ON input_sessions (input_source_device_id, started_at);
CREATE INDEX idx_input_sessions_target ON input_sessions (active_target_device_id, started_at);
CREATE INDEX idx_input_sessions_open ON input_sessions (state) WHERE state NOT IN ('Closed', 'Error');

-- 7. 剪贴板去重记录（仅接收侧登记；不存原文/图片/文件内容；24h TTL）
CREATE TABLE clipboard_sync_records (
    sync_id          TEXT PRIMARY KEY CHECK (length(sync_id) = 36),
    source_device_id TEXT NOT NULL CHECK (length(source_device_id) = 36),
    peer_device_id   TEXT NOT NULL CHECK (length(peer_device_id) = 36),
    content_hash     TEXT NOT NULL CHECK (length(content_hash) = 64 AND content_hash NOT GLOB '*[^0-9a-f]*'),
    content_type     TEXT NOT NULL CHECK (content_type IN ('text', 'image', 'file_list')),
    content_size     INTEGER NOT NULL CHECK (content_size >= 0),
    created_at       TEXT NOT NULL,
    expires_at       TEXT NOT NULL,
    CHECK (expires_at > created_at)
);

CREATE INDEX idx_clipboard_records_expires_at ON clipboard_sync_records (expires_at);
CREATE INDEX idx_clipboard_records_source ON clipboard_sync_records (source_device_id, created_at);

-- 8. 文件传输任务（保留 30 天历史；不存本地完成路径，文件级路径在 transfer_files）
CREATE TABLE transfer_tasks (
    id                 TEXT PRIMARY KEY CHECK (length(id) = 36),
    direction          TEXT NOT NULL CHECK (direction IN ('send', 'receive')),
    peer_device_id     TEXT NOT NULL CHECK (length(peer_device_id) = 36),
    status             TEXT NOT NULL CHECK (status IN (
                       'Pending', 'WaitingApproval', 'Preparing', 'Transferring', 'Paused',
                       'Interrupted', 'Verifying', 'Completed', 'Failed', 'Cancelled')),
    root_name          TEXT NOT NULL CHECK (length(root_name) BETWEEN 1 AND 255),
    total_bytes        INTEGER NOT NULL DEFAULT 0 CHECK (total_bytes >= 0),
    transferred_bytes  INTEGER NOT NULL DEFAULT 0 CHECK (transferred_bytes >= 0 AND transferred_bytes <= total_bytes),
    file_count         INTEGER NOT NULL DEFAULT 0 CHECK (file_count >= 0),
    created_at         TEXT NOT NULL,
    updated_at         TEXT NOT NULL,
    completed_at       TEXT,
    error_code         INTEGER CHECK (error_code IS NULL OR error_code BETWEEN 1001 AND 6999),
    source_offer_id    TEXT CHECK (source_offer_id IS NULL OR length(source_offer_id) = 36),
    manifest_hash      TEXT CHECK (manifest_hash IS NULL OR
                       (length(manifest_hash) = 64 AND manifest_hash NOT GLOB '*[^0-9a-f]*')),
    CHECK (
        (status IN ('Completed', 'Failed', 'Cancelled') AND completed_at IS NOT NULL)
        OR (status NOT IN ('Completed', 'Failed', 'Cancelled') AND completed_at IS NULL)
    ),
    CHECK (status <> 'Failed' OR error_code IS NOT NULL),
    CHECK (status <> 'Completed' OR error_code IS NULL)
);

CREATE INDEX idx_transfer_tasks_status ON transfer_tasks (status, updated_at);
CREATE INDEX idx_transfer_tasks_created_at ON transfer_tasks (created_at);
CREATE INDEX idx_transfer_tasks_peer ON transfer_tasks (peer_device_id, created_at);
CREATE INDEX idx_transfer_tasks_completed_at ON transfer_tasks (completed_at);
CREATE UNIQUE INDEX uq_transfer_tasks_source_offer
    ON transfer_tasks (source_offer_id) WHERE source_offer_id IS NOT NULL;

-- 9. 传输文件/目录行（唯一真实外键；UNIQUE(task_id, relative_path)）
--    source_path 仅发送端写（发送源绝对路径，用于重启/续传），接收端为 NULL；不得导出/记日志。
CREATE TABLE transfer_files (
    id                 TEXT PRIMARY KEY CHECK (length(id) = 36),
    task_id            TEXT NOT NULL REFERENCES transfer_tasks (id) ON DELETE CASCADE,
    relative_path      TEXT NOT NULL CHECK (length(relative_path) BETWEEN 1 AND 1024),
    is_dir             INTEGER NOT NULL DEFAULT 0 CHECK (is_dir IN (0, 1)),
    file_size          INTEGER NOT NULL DEFAULT 0 CHECK (file_size >= 0),
    sha256             TEXT CHECK (sha256 IS NULL OR
                       (length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9a-f]*')),
    completed_ranges   TEXT CHECK (completed_ranges IS NULL OR json_valid(completed_ranges)),
    temp_path          TEXT,
    final_path         TEXT,
    status             TEXT NOT NULL DEFAULT 'Pending' CHECK (status IN (
                       'Pending', 'Transferring', 'Paused', 'Interrupted', 'Verifying',
                       'Completed', 'Failed', 'Cancelled')),
    updated_at         TEXT NOT NULL,
    source_path        TEXT CHECK (source_path IS NULL OR length(source_path) > 0),
    retry_count        INTEGER NOT NULL DEFAULT 0 CHECK (retry_count BETWEEN 0 AND 2),
    UNIQUE (task_id, relative_path),
    CHECK (is_dir = 0 OR (sha256 IS NULL AND completed_ranges IS NULL AND file_size = 0)),
    CHECK (is_dir = 1 OR sha256 IS NOT NULL)
);

CREATE INDEX idx_transfer_files_status ON transfer_files (status);

-- 10. 设置键值（JSON；默认值见 05 5.5；source_mode/锁定等运行时状态不入库）
CREATE TABLE app_settings (
    key          TEXT PRIMARY KEY CHECK (length(key) BETWEEN 1 AND 128),
    value_json   TEXT NOT NULL CHECK (json_valid(value_json)),
    updated_at   TEXT NOT NULL
);

CREATE TABLE group_configs (
    group_id TEXT NOT NULL CHECK (length(group_id) = 36),
    epoch INTEGER NOT NULL CHECK (epoch > 0),
    digest TEXT NOT NULL UNIQUE CHECK (length(digest) = 64 AND digest NOT GLOB '*[^0-9a-f]*'),
    previous_digest TEXT NOT NULL CHECK (length(previous_digest) = 64),
    coordinator_id TEXT NOT NULL CHECK (length(coordinator_id) = 36),
    canonical BLOB NOT NULL,
    commit_evidence BLOB NOT NULL,
    committed_at TEXT NOT NULL,
    PRIMARY KEY (group_id, epoch)
);
CREATE TABLE group_state (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    group_id TEXT NOT NULL,
    committed_epoch INTEGER NOT NULL CHECK (committed_epoch > 0),
    fenced_epoch INTEGER NOT NULL CHECK (fenced_epoch >= committed_epoch),
    state TEXT NOT NULL CHECK (state IN ('active','frozen','left')),
    FOREIGN KEY (group_id, committed_epoch) REFERENCES group_configs(group_id, epoch)
);
CREATE TABLE group_proposals (
    group_id TEXT NOT NULL,
    old_epoch INTEGER NOT NULL CHECK (old_epoch >= 0),
    new_epoch INTEGER NOT NULL CHECK (new_epoch = old_epoch + 1),
    proposal_digest TEXT NOT NULL CHECK (length(proposal_digest) = 64),
    canonical BLOB NOT NULL,
    local_signature BLOB,
    cleanup_complete INTEGER NOT NULL DEFAULT 0 CHECK (cleanup_complete IN (0,1)),
    status TEXT NOT NULL CHECK (status IN ('fenced','signed','committed')),
    CHECK (status <> 'signed' OR (local_signature IS NOT NULL AND cleanup_complete = 1)),
    PRIMARY KEY (group_id, old_epoch)
);
PRAGMA application_id = 1263294770;
PRAGMA user_version = 2;
