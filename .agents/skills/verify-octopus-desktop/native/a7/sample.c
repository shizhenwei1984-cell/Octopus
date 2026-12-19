#include <libproc.h>
#include <mach/mach.h>
#include <mach/mach_time.h>
#include <mach/task_info.h>
#include <stdint.h>
#include <string.h>
#include <sys/resource.h>
#include <unistd.h>

static uint64_t ticks_to_ns(uint64_t ticks, mach_timebase_info_data_t tb) {
    if (tb.denom == 0) return 0;
    return (uint64_t)(((__uint128_t)ticks * tb.numer) / tb.denom);
}

/* Shared monotonic nanosecond clock helper used identically by both the
 * harness child process (phase markers, GPU probe, in-process VM sampler)
 * and the external parent sampler (proc_pid_rusage snapshots).
 */
uint64_t monotonic_now_ns(void) {
    mach_timebase_info_data_t tb = {0, 0};
    mach_timebase_info(&tb);
    return ticks_to_ns(mach_absolute_time(), tb);
}

/* Sample ONLY the caller-supplied owned child PID via proc_pid_rusage(RUSAGE_INFO_V6).
 * Never enumerates processes. Returns 0 on success, nonzero on error.
 * out[0] = monotonic timestamp (ns)
 * out[1] = user CPU time (ns)
 * out[2] = system CPU time (ns)
 * out[3] = package idle wakeups
 * out[4] = interrupt wakeups
 * out[5] = physical footprint (bytes)
 * out[6] = energy (nanojoules)
 * out[7] = proc start abstime (kernel identity token for PID reuse protection)
 */
int snapshot(pid_t pid, uint64_t out[8]) {
    if (pid <= 0 || !out) return -1;
    struct rusage_info_v6 ri;
    memset(&ri, 0, sizeof(ri));
    mach_timebase_info_data_t tb = {0, 0};
    mach_timebase_info(&tb);
    int rc = proc_pid_rusage(pid, RUSAGE_INFO_V6, (rusage_info_t *)&ri);
    if (rc != 0) return rc;
    uint64_t now = mach_absolute_time();
    out[0] = ticks_to_ns(now, tb);
    out[1] = ticks_to_ns(ri.ri_user_time, tb);
    out[2] = ticks_to_ns(ri.ri_system_time, tb);
    out[3] = ri.ri_pkg_idle_wkups;
    out[4] = ri.ri_interrupt_wkups;
    out[5] = ri.ri_phys_footprint;
    out[6] = ri.ri_energy_nj;
    out[7] = ri.ri_proc_start_abstime;
    return 0;
}

uint64_t self_start_abstime(void) {
    struct rusage_info_v6 ri;
    memset(&ri, 0, sizeof(ri));
    if (proc_pid_rusage(getpid(), RUSAGE_INFO_V6, (rusage_info_t *)&ri) != 0) {
        return 0;
    }
    return ri.ri_proc_start_abstime;
}

typedef struct {
    uint64_t t_ns;
    int32_t kern_rc;
    uint32_t returned_count;
    uint32_t expected_rev1_count;
    uint32_t expected_rev3_count;
    int32_t has_rev1;
    int32_t has_rev3;
    uint64_t phys_footprint;
    uint64_t internal_bytes;
    uint64_t external_bytes;
    uint64_t reusable_bytes;
    uint64_t compressed_bytes;
    uint64_t purgeable_volatile_resident;
    uint64_t purgeable_volatile_pmap;
    uint64_t resident_size;
    int64_t ledger_phys_footprint_peak;
    int64_t ledger_purgeable_nonvolatile;
    int64_t ledger_purgeable_volatile;
    int64_t ledger_tag_graphics_footprint;
    int64_t ledger_tag_graphics_footprint_compressed;
    int64_t ledger_tag_graphics_nofootprint;
    int64_t ledger_tag_graphics_nofootprint_compressed;
    int64_t ledger_tag_media_footprint;
    int64_t ledger_tag_neural_footprint;
} SelfVmInfo;

/* Passive in-process task_info(mach_task_self(), TASK_VM_INFO, ...) with SDK rev count checks. */
int self_vm_info(SelfVmInfo *out) {
    if (!out) return -1;
    memset(out, 0, sizeof(SelfVmInfo));
    out->t_ns = monotonic_now_ns();
    out->expected_rev1_count = (uint32_t)TASK_VM_INFO_REV1_COUNT;
    out->expected_rev3_count = (uint32_t)TASK_VM_INFO_REV3_COUNT;

    task_vm_info_data_t info;
    memset(&info, 0, sizeof(info));
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    kern_return_t kr = task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &count);
    out->kern_rc = (int32_t)kr;
    out->returned_count = (uint32_t)count;
    if (kr != KERN_SUCCESS) {
        return (int)kr;
    }

    if (count >= TASK_VM_INFO_REV1_COUNT) {
        out->has_rev1 = 1;
        out->phys_footprint = (uint64_t)info.phys_footprint;
        out->internal_bytes = (uint64_t)info.internal;
        out->external_bytes = (uint64_t)info.external;
        out->reusable_bytes = (uint64_t)info.reusable;
        out->compressed_bytes = (uint64_t)info.compressed;
        out->purgeable_volatile_resident = (uint64_t)info.purgeable_volatile_resident;
        out->purgeable_volatile_pmap = (uint64_t)info.purgeable_volatile_pmap;
        out->resident_size = (uint64_t)info.resident_size;
    }
    if (count >= TASK_VM_INFO_REV3_COUNT) {
        out->has_rev3 = 1;
        out->ledger_phys_footprint_peak = info.ledger_phys_footprint_peak;
        out->ledger_purgeable_nonvolatile = info.ledger_purgeable_nonvolatile;
        out->ledger_purgeable_volatile = info.ledger_purgeable_volatile;
        out->ledger_tag_graphics_footprint = info.ledger_tag_graphics_footprint;
        out->ledger_tag_graphics_footprint_compressed = info.ledger_tag_graphics_footprint_compressed;
        out->ledger_tag_graphics_nofootprint = info.ledger_tag_graphics_nofootprint;
        out->ledger_tag_graphics_nofootprint_compressed = info.ledger_tag_graphics_nofootprint_compressed;
        out->ledger_tag_media_footprint = info.ledger_tag_media_footprint;
        out->ledger_tag_neural_footprint = info.ledger_tag_neural_footprint;
    }
    return 0;
}
