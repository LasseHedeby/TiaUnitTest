from google.protobuf.internal import containers as _containers
from google.protobuf.internal import enum_type_wrapper as _enum_type_wrapper
from google.protobuf import descriptor as _descriptor
from google.protobuf import message as _message
from collections.abc import Iterable as _Iterable, Mapping as _Mapping
from typing import ClassVar as _ClassVar, Optional as _Optional, Union as _Union

DESCRIPTOR: _descriptor.FileDescriptor

class CpuType(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    CPU_TYPE_UNSPECIFIED: _ClassVar[CpuType]
    CPU_TYPE_S7_1500: _ClassVar[CpuType]
    CPU_TYPE_S7_1200_G2: _ClassVar[CpuType]

class OperatingState(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    OPERATING_STATE_UNSPECIFIED: _ClassVar[OperatingState]
    OPERATING_STATE_OFF: _ClassVar[OperatingState]
    OPERATING_STATE_BOOTING: _ClassVar[OperatingState]
    OPERATING_STATE_STOP: _ClassVar[OperatingState]
    OPERATING_STATE_STARTUP: _ClassVar[OperatingState]
    OPERATING_STATE_RUN: _ClassVar[OperatingState]
    OPERATING_STATE_FREEZE: _ClassVar[OperatingState]

class ResetMode(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    RESET_MODE_UNSPECIFIED: _ClassVar[ResetMode]
    RESET_MODE_COLD_RESTART: _ClassVar[ResetMode]
    RESET_MODE_SNAPSHOT_RESTORE: _ClassVar[ResetMode]
    RESET_MODE_NONE: _ClassVar[ResetMode]

class BuildPhase(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    BUILD_PHASE_UNSPECIFIED: _ClassVar[BuildPhase]
    BUILD_PHASE_PREPARING: _ClassVar[BuildPhase]
    BUILD_PHASE_BOOTING_PLCSIM: _ClassVar[BuildPhase]
    BUILD_PHASE_OPENING_TIA: _ClassVar[BuildPhase]
    BUILD_PHASE_IMPORTING_SOURCES: _ClassVar[BuildPhase]
    BUILD_PHASE_COMPILING: _ClassVar[BuildPhase]
    BUILD_PHASE_DOWNLOADING: _ClassVar[BuildPhase]
    BUILD_PHASE_PACKING_VSMC: _ClassVar[BuildPhase]
    BUILD_PHASE_DONE: _ClassVar[BuildPhase]
    BUILD_PHASE_FAILED: _ClassVar[BuildPhase]

class DiagnosticSeverity(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    DIAGNOSTIC_SEVERITY_UNSPECIFIED: _ClassVar[DiagnosticSeverity]
    DIAGNOSTIC_SEVERITY_INFO: _ClassVar[DiagnosticSeverity]
    DIAGNOSTIC_SEVERITY_WARNING: _ClassVar[DiagnosticSeverity]
    DIAGNOSTIC_SEVERITY_ERROR: _ClassVar[DiagnosticSeverity]
CPU_TYPE_UNSPECIFIED: CpuType
CPU_TYPE_S7_1500: CpuType
CPU_TYPE_S7_1200_G2: CpuType
OPERATING_STATE_UNSPECIFIED: OperatingState
OPERATING_STATE_OFF: OperatingState
OPERATING_STATE_BOOTING: OperatingState
OPERATING_STATE_STOP: OperatingState
OPERATING_STATE_STARTUP: OperatingState
OPERATING_STATE_RUN: OperatingState
OPERATING_STATE_FREEZE: OperatingState
RESET_MODE_UNSPECIFIED: ResetMode
RESET_MODE_COLD_RESTART: ResetMode
RESET_MODE_SNAPSHOT_RESTORE: ResetMode
RESET_MODE_NONE: ResetMode
BUILD_PHASE_UNSPECIFIED: BuildPhase
BUILD_PHASE_PREPARING: BuildPhase
BUILD_PHASE_BOOTING_PLCSIM: BuildPhase
BUILD_PHASE_OPENING_TIA: BuildPhase
BUILD_PHASE_IMPORTING_SOURCES: BuildPhase
BUILD_PHASE_COMPILING: BuildPhase
BUILD_PHASE_DOWNLOADING: BuildPhase
BUILD_PHASE_PACKING_VSMC: BuildPhase
BUILD_PHASE_DONE: BuildPhase
BUILD_PHASE_FAILED: BuildPhase
DIAGNOSTIC_SEVERITY_UNSPECIFIED: DiagnosticSeverity
DIAGNOSTIC_SEVERITY_INFO: DiagnosticSeverity
DIAGNOSTIC_SEVERITY_WARNING: DiagnosticSeverity
DIAGNOSTIC_SEVERITY_ERROR: DiagnosticSeverity

class PlcValue(_message.Message):
    __slots__ = ("bool_val", "int_val", "uint_val", "float_val", "duration_ns", "string_val", "raw_bytes", "iec_type_hint")
    BOOL_VAL_FIELD_NUMBER: _ClassVar[int]
    INT_VAL_FIELD_NUMBER: _ClassVar[int]
    UINT_VAL_FIELD_NUMBER: _ClassVar[int]
    FLOAT_VAL_FIELD_NUMBER: _ClassVar[int]
    DURATION_NS_FIELD_NUMBER: _ClassVar[int]
    STRING_VAL_FIELD_NUMBER: _ClassVar[int]
    RAW_BYTES_FIELD_NUMBER: _ClassVar[int]
    IEC_TYPE_HINT_FIELD_NUMBER: _ClassVar[int]
    bool_val: bool
    int_val: int
    uint_val: int
    float_val: float
    duration_ns: int
    string_val: str
    raw_bytes: bytes
    iec_type_hint: str
    def __init__(self, bool_val: _Optional[bool] = ..., int_val: _Optional[int] = ..., uint_val: _Optional[int] = ..., float_val: _Optional[float] = ..., duration_ns: _Optional[int] = ..., string_val: _Optional[str] = ..., raw_bytes: _Optional[bytes] = ..., iec_type_hint: _Optional[str] = ...) -> None: ...

class TagWrite(_message.Message):
    __slots__ = ("path", "value")
    PATH_FIELD_NUMBER: _ClassVar[int]
    VALUE_FIELD_NUMBER: _ClassVar[int]
    path: str
    value: PlcValue
    def __init__(self, path: _Optional[str] = ..., value: _Optional[_Union[PlcValue, _Mapping]] = ...) -> None: ...

class TagRead(_message.Message):
    __slots__ = ("path", "value", "error")
    PATH_FIELD_NUMBER: _ClassVar[int]
    VALUE_FIELD_NUMBER: _ClassVar[int]
    ERROR_FIELD_NUMBER: _ClassVar[int]
    path: str
    value: PlcValue
    error: str
    def __init__(self, path: _Optional[str] = ..., value: _Optional[_Union[PlcValue, _Mapping]] = ..., error: _Optional[str] = ...) -> None: ...

class TagDescriptor(_message.Message):
    __slots__ = ("path", "data_type", "area")
    PATH_FIELD_NUMBER: _ClassVar[int]
    DATA_TYPE_FIELD_NUMBER: _ClassVar[int]
    AREA_FIELD_NUMBER: _ClassVar[int]
    path: str
    data_type: str
    area: str
    def __init__(self, path: _Optional[str] = ..., data_type: _Optional[str] = ..., area: _Optional[str] = ...) -> None: ...

class HasArtifactRequest(_message.Message):
    __slots__ = ("sha256",)
    SHA256_FIELD_NUMBER: _ClassVar[int]
    sha256: str
    def __init__(self, sha256: _Optional[str] = ...) -> None: ...

class HasArtifactResponse(_message.Message):
    __slots__ = ("exists", "size_bytes")
    EXISTS_FIELD_NUMBER: _ClassVar[int]
    SIZE_BYTES_FIELD_NUMBER: _ClassVar[int]
    exists: bool
    size_bytes: int
    def __init__(self, exists: _Optional[bool] = ..., size_bytes: _Optional[int] = ...) -> None: ...

class UploadArtifactChunk(_message.Message):
    __slots__ = ("sha256", "filename", "data")
    SHA256_FIELD_NUMBER: _ClassVar[int]
    FILENAME_FIELD_NUMBER: _ClassVar[int]
    DATA_FIELD_NUMBER: _ClassVar[int]
    sha256: str
    filename: str
    data: bytes
    def __init__(self, sha256: _Optional[str] = ..., filename: _Optional[str] = ..., data: _Optional[bytes] = ...) -> None: ...

class UploadArtifactResponse(_message.Message):
    __slots__ = ("sha256", "size_bytes")
    SHA256_FIELD_NUMBER: _ClassVar[int]
    SIZE_BYTES_FIELD_NUMBER: _ClassVar[int]
    sha256: str
    size_bytes: int
    def __init__(self, sha256: _Optional[str] = ..., size_bytes: _Optional[int] = ...) -> None: ...

class DownloadArtifactRequest(_message.Message):
    __slots__ = ("sha256",)
    SHA256_FIELD_NUMBER: _ClassVar[int]
    sha256: str
    def __init__(self, sha256: _Optional[str] = ...) -> None: ...

class DownloadArtifactChunk(_message.Message):
    __slots__ = ("data",)
    DATA_FIELD_NUMBER: _ClassVar[int]
    data: bytes
    def __init__(self, data: _Optional[bytes] = ...) -> None: ...

class GetAgentInfoRequest(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class GetAgentInfoResponse(_message.Message):
    __slots__ = ("agent_version", "driver_name", "plcsim_api_version", "os_description", "max_instances", "active_sessions", "is_elevated", "warnings")
    AGENT_VERSION_FIELD_NUMBER: _ClassVar[int]
    DRIVER_NAME_FIELD_NUMBER: _ClassVar[int]
    PLCSIM_API_VERSION_FIELD_NUMBER: _ClassVar[int]
    OS_DESCRIPTION_FIELD_NUMBER: _ClassVar[int]
    MAX_INSTANCES_FIELD_NUMBER: _ClassVar[int]
    ACTIVE_SESSIONS_FIELD_NUMBER: _ClassVar[int]
    IS_ELEVATED_FIELD_NUMBER: _ClassVar[int]
    WARNINGS_FIELD_NUMBER: _ClassVar[int]
    agent_version: str
    driver_name: str
    plcsim_api_version: str
    os_description: str
    max_instances: int
    active_sessions: int
    is_elevated: bool
    warnings: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, agent_version: _Optional[str] = ..., driver_name: _Optional[str] = ..., plcsim_api_version: _Optional[str] = ..., os_description: _Optional[str] = ..., max_instances: _Optional[int] = ..., active_sessions: _Optional[int] = ..., is_elevated: _Optional[bool] = ..., warnings: _Optional[_Iterable[str]] = ...) -> None: ...

class CreateSessionRequest(_message.Message):
    __slots__ = ("vsmc_sha256", "cpu_type", "db_filters", "include_non_hmi_tags", "lease_ttl_seconds", "instance_name_hint", "attach_existing_instance")
    VSMC_SHA256_FIELD_NUMBER: _ClassVar[int]
    CPU_TYPE_FIELD_NUMBER: _ClassVar[int]
    DB_FILTERS_FIELD_NUMBER: _ClassVar[int]
    INCLUDE_NON_HMI_TAGS_FIELD_NUMBER: _ClassVar[int]
    LEASE_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    INSTANCE_NAME_HINT_FIELD_NUMBER: _ClassVar[int]
    ATTACH_EXISTING_INSTANCE_FIELD_NUMBER: _ClassVar[int]
    vsmc_sha256: str
    cpu_type: CpuType
    db_filters: _containers.RepeatedScalarFieldContainer[str]
    include_non_hmi_tags: bool
    lease_ttl_seconds: int
    instance_name_hint: str
    attach_existing_instance: str
    def __init__(self, vsmc_sha256: _Optional[str] = ..., cpu_type: _Optional[_Union[CpuType, str]] = ..., db_filters: _Optional[_Iterable[str]] = ..., include_non_hmi_tags: _Optional[bool] = ..., lease_ttl_seconds: _Optional[int] = ..., instance_name_hint: _Optional[str] = ..., attach_existing_instance: _Optional[str] = ...) -> None: ...

class CreateSessionResponse(_message.Message):
    __slots__ = ("session_id", "instance_name", "state", "tag_count")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    INSTANCE_NAME_FIELD_NUMBER: _ClassVar[int]
    STATE_FIELD_NUMBER: _ClassVar[int]
    TAG_COUNT_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    instance_name: str
    state: OperatingState
    tag_count: int
    def __init__(self, session_id: _Optional[str] = ..., instance_name: _Optional[str] = ..., state: _Optional[_Union[OperatingState, str]] = ..., tag_count: _Optional[int] = ...) -> None: ...

class ResetSessionRequest(_message.Message):
    __slots__ = ("session_id", "mode")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    MODE_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    mode: ResetMode
    def __init__(self, session_id: _Optional[str] = ..., mode: _Optional[_Union[ResetMode, str]] = ...) -> None: ...

class ResetSessionResponse(_message.Message):
    __slots__ = ("state", "plc_time_ns", "cycle_count")
    STATE_FIELD_NUMBER: _ClassVar[int]
    PLC_TIME_NS_FIELD_NUMBER: _ClassVar[int]
    CYCLE_COUNT_FIELD_NUMBER: _ClassVar[int]
    state: OperatingState
    plc_time_ns: int
    cycle_count: int
    def __init__(self, state: _Optional[_Union[OperatingState, str]] = ..., plc_time_ns: _Optional[int] = ..., cycle_count: _Optional[int] = ...) -> None: ...

class DestroySessionRequest(_message.Message):
    __slots__ = ("session_id",)
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    def __init__(self, session_id: _Optional[str] = ...) -> None: ...

class DestroySessionResponse(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class HeartbeatRequest(_message.Message):
    __slots__ = ("session_id", "extend_ttl_seconds")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    EXTEND_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    extend_ttl_seconds: int
    def __init__(self, session_id: _Optional[str] = ..., extend_ttl_seconds: _Optional[int] = ...) -> None: ...

class HeartbeatResponse(_message.Message):
    __slots__ = ("expires_at_unix_ms",)
    EXPIRES_AT_UNIX_MS_FIELD_NUMBER: _ClassVar[int]
    expires_at_unix_ms: int
    def __init__(self, expires_at_unix_ms: _Optional[int] = ...) -> None: ...

class ListSessionsRequest(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class SessionSummary(_message.Message):
    __slots__ = ("session_id", "instance_name", "cpu_type", "state", "created_at_unix_ms", "expires_at_unix_ms")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    INSTANCE_NAME_FIELD_NUMBER: _ClassVar[int]
    CPU_TYPE_FIELD_NUMBER: _ClassVar[int]
    STATE_FIELD_NUMBER: _ClassVar[int]
    CREATED_AT_UNIX_MS_FIELD_NUMBER: _ClassVar[int]
    EXPIRES_AT_UNIX_MS_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    instance_name: str
    cpu_type: CpuType
    state: OperatingState
    created_at_unix_ms: int
    expires_at_unix_ms: int
    def __init__(self, session_id: _Optional[str] = ..., instance_name: _Optional[str] = ..., cpu_type: _Optional[_Union[CpuType, str]] = ..., state: _Optional[_Union[OperatingState, str]] = ..., created_at_unix_ms: _Optional[int] = ..., expires_at_unix_ms: _Optional[int] = ...) -> None: ...

class ListSessionsResponse(_message.Message):
    __slots__ = ("sessions",)
    SESSIONS_FIELD_NUMBER: _ClassVar[int]
    sessions: _containers.RepeatedCompositeFieldContainer[SessionSummary]
    def __init__(self, sessions: _Optional[_Iterable[_Union[SessionSummary, _Mapping]]] = ...) -> None: ...

class SyncTagsRequest(_message.Message):
    __slots__ = ("session_id", "db_filters", "include_non_hmi_tags", "return_descriptors")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    DB_FILTERS_FIELD_NUMBER: _ClassVar[int]
    INCLUDE_NON_HMI_TAGS_FIELD_NUMBER: _ClassVar[int]
    RETURN_DESCRIPTORS_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    db_filters: _containers.RepeatedScalarFieldContainer[str]
    include_non_hmi_tags: bool
    return_descriptors: bool
    def __init__(self, session_id: _Optional[str] = ..., db_filters: _Optional[_Iterable[str]] = ..., include_non_hmi_tags: _Optional[bool] = ..., return_descriptors: _Optional[bool] = ...) -> None: ...

class SyncTagsResponse(_message.Message):
    __slots__ = ("tag_count", "tags")
    TAG_COUNT_FIELD_NUMBER: _ClassVar[int]
    TAGS_FIELD_NUMBER: _ClassVar[int]
    tag_count: int
    tags: _containers.RepeatedCompositeFieldContainer[TagDescriptor]
    def __init__(self, tag_count: _Optional[int] = ..., tags: _Optional[_Iterable[_Union[TagDescriptor, _Mapping]]] = ...) -> None: ...

class ReadTagsRequest(_message.Message):
    __slots__ = ("session_id", "paths")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    PATHS_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    paths: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, session_id: _Optional[str] = ..., paths: _Optional[_Iterable[str]] = ...) -> None: ...

class ReadTagsResponse(_message.Message):
    __slots__ = ("values", "plc_time_ns", "cycle_count")
    VALUES_FIELD_NUMBER: _ClassVar[int]
    PLC_TIME_NS_FIELD_NUMBER: _ClassVar[int]
    CYCLE_COUNT_FIELD_NUMBER: _ClassVar[int]
    values: _containers.RepeatedCompositeFieldContainer[TagRead]
    plc_time_ns: int
    cycle_count: int
    def __init__(self, values: _Optional[_Iterable[_Union[TagRead, _Mapping]]] = ..., plc_time_ns: _Optional[int] = ..., cycle_count: _Optional[int] = ...) -> None: ...

class WriteTagsRequest(_message.Message):
    __slots__ = ("session_id", "writes")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    WRITES_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    writes: _containers.RepeatedCompositeFieldContainer[TagWrite]
    def __init__(self, session_id: _Optional[str] = ..., writes: _Optional[_Iterable[_Union[TagWrite, _Mapping]]] = ...) -> None: ...

class WriteTagsResponse(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class StepCyclesRequest(_message.Message):
    __slots__ = ("session_id", "cycles")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    CYCLES_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    cycles: int
    def __init__(self, session_id: _Optional[str] = ..., cycles: _Optional[int] = ...) -> None: ...

class AdvanceTimeRequest(_message.Message):
    __slots__ = ("session_id", "duration_ns", "scale_factor")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    DURATION_NS_FIELD_NUMBER: _ClassVar[int]
    SCALE_FACTOR_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    duration_ns: int
    scale_factor: float
    def __init__(self, session_id: _Optional[str] = ..., duration_ns: _Optional[int] = ..., scale_factor: _Optional[float] = ...) -> None: ...

class StepResult(_message.Message):
    __slots__ = ("plc_time_ns", "cycle_count", "state")
    PLC_TIME_NS_FIELD_NUMBER: _ClassVar[int]
    CYCLE_COUNT_FIELD_NUMBER: _ClassVar[int]
    STATE_FIELD_NUMBER: _ClassVar[int]
    plc_time_ns: int
    cycle_count: int
    state: OperatingState
    def __init__(self, plc_time_ns: _Optional[int] = ..., cycle_count: _Optional[int] = ..., state: _Optional[_Union[OperatingState, str]] = ...) -> None: ...

class ExecuteStepRequest(_message.Message):
    __slots__ = ("session_id", "writes", "cycles", "duration_ns", "scale_factor", "read_paths")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    WRITES_FIELD_NUMBER: _ClassVar[int]
    CYCLES_FIELD_NUMBER: _ClassVar[int]
    DURATION_NS_FIELD_NUMBER: _ClassVar[int]
    SCALE_FACTOR_FIELD_NUMBER: _ClassVar[int]
    READ_PATHS_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    writes: _containers.RepeatedCompositeFieldContainer[TagWrite]
    cycles: int
    duration_ns: int
    scale_factor: float
    read_paths: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, session_id: _Optional[str] = ..., writes: _Optional[_Iterable[_Union[TagWrite, _Mapping]]] = ..., cycles: _Optional[int] = ..., duration_ns: _Optional[int] = ..., scale_factor: _Optional[float] = ..., read_paths: _Optional[_Iterable[str]] = ...) -> None: ...

class ExecuteStepResponse(_message.Message):
    __slots__ = ("values", "plc_time_ns", "cycle_count", "state")
    VALUES_FIELD_NUMBER: _ClassVar[int]
    PLC_TIME_NS_FIELD_NUMBER: _ClassVar[int]
    CYCLE_COUNT_FIELD_NUMBER: _ClassVar[int]
    STATE_FIELD_NUMBER: _ClassVar[int]
    values: _containers.RepeatedCompositeFieldContainer[TagRead]
    plc_time_ns: int
    cycle_count: int
    state: OperatingState
    def __init__(self, values: _Optional[_Iterable[_Union[TagRead, _Mapping]]] = ..., plc_time_ns: _Optional[int] = ..., cycle_count: _Optional[int] = ..., state: _Optional[_Union[OperatingState, str]] = ...) -> None: ...

class ListTemplatesRequest(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class TemplateInfo(_message.Message):
    __slots__ = ("template_id", "filename", "tia_version")
    TEMPLATE_ID_FIELD_NUMBER: _ClassVar[int]
    FILENAME_FIELD_NUMBER: _ClassVar[int]
    TIA_VERSION_FIELD_NUMBER: _ClassVar[int]
    template_id: str
    filename: str
    tia_version: str
    def __init__(self, template_id: _Optional[str] = ..., filename: _Optional[str] = ..., tia_version: _Optional[str] = ...) -> None: ...

class ListTemplatesResponse(_message.Message):
    __slots__ = ("openness_enabled", "templates")
    OPENNESS_ENABLED_FIELD_NUMBER: _ClassVar[int]
    TEMPLATES_FIELD_NUMBER: _ClassVar[int]
    openness_enabled: bool
    templates: _containers.RepeatedCompositeFieldContainer[TemplateInfo]
    def __init__(self, openness_enabled: _Optional[bool] = ..., templates: _Optional[_Iterable[_Union[TemplateInfo, _Mapping]]] = ...) -> None: ...

class CheckBuildCacheRequest(_message.Message):
    __slots__ = ("build_key",)
    BUILD_KEY_FIELD_NUMBER: _ClassVar[int]
    build_key: str
    def __init__(self, build_key: _Optional[str] = ...) -> None: ...

class CheckBuildCacheResponse(_message.Message):
    __slots__ = ("hit", "vsmc_sha256", "size_bytes")
    HIT_FIELD_NUMBER: _ClassVar[int]
    VSMC_SHA256_FIELD_NUMBER: _ClassVar[int]
    SIZE_BYTES_FIELD_NUMBER: _ClassVar[int]
    hit: bool
    vsmc_sha256: str
    size_bytes: int
    def __init__(self, hit: _Optional[bool] = ..., vsmc_sha256: _Optional[str] = ..., size_bytes: _Optional[int] = ...) -> None: ...

class BuildSourceFile(_message.Message):
    __slots__ = ("filename", "content", "import_order")
    FILENAME_FIELD_NUMBER: _ClassVar[int]
    CONTENT_FIELD_NUMBER: _ClassVar[int]
    IMPORT_ORDER_FIELD_NUMBER: _ClassVar[int]
    filename: str
    content: bytes
    import_order: int
    def __init__(self, filename: _Optional[str] = ..., content: _Optional[bytes] = ..., import_order: _Optional[int] = ...) -> None: ...

class BuildDiagnostic(_message.Message):
    __slots__ = ("severity", "block_name", "message")
    SEVERITY_FIELD_NUMBER: _ClassVar[int]
    BLOCK_NAME_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    severity: DiagnosticSeverity
    block_name: str
    message: str
    def __init__(self, severity: _Optional[_Union[DiagnosticSeverity, str]] = ..., block_name: _Optional[str] = ..., message: _Optional[str] = ...) -> None: ...

class BuildVsmcRequest(_message.Message):
    __slots__ = ("build_key", "cpu_type", "template_id", "plc_name", "sources", "force_rebuild")
    BUILD_KEY_FIELD_NUMBER: _ClassVar[int]
    CPU_TYPE_FIELD_NUMBER: _ClassVar[int]
    TEMPLATE_ID_FIELD_NUMBER: _ClassVar[int]
    PLC_NAME_FIELD_NUMBER: _ClassVar[int]
    SOURCES_FIELD_NUMBER: _ClassVar[int]
    FORCE_REBUILD_FIELD_NUMBER: _ClassVar[int]
    build_key: str
    cpu_type: CpuType
    template_id: str
    plc_name: str
    sources: _containers.RepeatedCompositeFieldContainer[BuildSourceFile]
    force_rebuild: bool
    def __init__(self, build_key: _Optional[str] = ..., cpu_type: _Optional[_Union[CpuType, str]] = ..., template_id: _Optional[str] = ..., plc_name: _Optional[str] = ..., sources: _Optional[_Iterable[_Union[BuildSourceFile, _Mapping]]] = ..., force_rebuild: _Optional[bool] = ...) -> None: ...

class BuildEvent(_message.Message):
    __slots__ = ("phase", "message", "diagnostics", "vsmc_sha256", "vsmc_size_bytes", "cache_hit", "success")
    PHASE_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    DIAGNOSTICS_FIELD_NUMBER: _ClassVar[int]
    VSMC_SHA256_FIELD_NUMBER: _ClassVar[int]
    VSMC_SIZE_BYTES_FIELD_NUMBER: _ClassVar[int]
    CACHE_HIT_FIELD_NUMBER: _ClassVar[int]
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    phase: BuildPhase
    message: str
    diagnostics: _containers.RepeatedCompositeFieldContainer[BuildDiagnostic]
    vsmc_sha256: str
    vsmc_size_bytes: int
    cache_hit: bool
    success: bool
    def __init__(self, phase: _Optional[_Union[BuildPhase, str]] = ..., message: _Optional[str] = ..., diagnostics: _Optional[_Iterable[_Union[BuildDiagnostic, _Mapping]]] = ..., vsmc_sha256: _Optional[str] = ..., vsmc_size_bytes: _Optional[int] = ..., cache_hit: _Optional[bool] = ..., success: _Optional[bool] = ...) -> None: ...
