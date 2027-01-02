// Tells a program outside the simulator the names of all L: variables: the list that the Behaviors window of the developer mode
// shows under "Global". SimConnect can read a variable, but only one whose name is known.
//
// Only needed while a profile is made ("FsCopilotExtras learn"). It reads names and nothing else, and does nothing until it is asked.
// Asked with the number to start at, it answers with as many names as fit, one after the other, each closed with a zero.
#include <cstdint>
#include <cstring>

#include <MSFS/MSFS.h>
#include <MSFS/MSFS_WindowsTypes.h>
#include <MSFS/Legacy/gauges.h>
#include <SimConnect.h>

#pragma clang diagnostic ignored "-Wdeprecated-declarations"

namespace
{
enum id : DWORD { ask = 1, page = 2 };
constexpr DWORD k_size = 8192;      // the most that fits in one piece

#pragma pack(push, 1)
struct answer
{
    uint32_t from;                  // what was asked
    uint32_t next;                  // where to go on, 0: that was all
    char     names[k_size - 8];
};
#pragma pack(pop)
static_assert(sizeof(answer) == k_size, "one piece");

HANDLE h_sim = 0;
answer out;

void CALLBACK dispatch(SIMCONNECT_RECV* data, DWORD, void*)
{
    if (data->dwID != SIMCONNECT_RECV_ID_CLIENT_DATA) return;
    const auto* cd = reinterpret_cast<const SIMCONNECT_RECV_CLIENT_DATA*>(data);
    if (cd->dwRequestID != ask) return;

    memset(&out, 0, sizeof(out));
    memcpy(&out.from, &cd->dwData, sizeof(out.from));
    size_t at = 0;
    for (uint32_t i = out.from;; i++)
    {
        const char* name = get_name_of_named_variable(static_cast<ID>(i));
        if (!name) break;
        const size_t n = strlen(name) + 1;
        if (n > 256) continue;
        if (at + n > sizeof(out.names)) { out.next = i; break; }
        memcpy(out.names + at, name, n);
        at += n;
    }
    (void)SimConnect_SetClientData(h_sim, page, page, 0, 0, sizeof(out), &out);
}
} // namespace

extern "C" MSFS_CALLBACK void module_init(void)
{
    if (FAILED(SimConnect_Open(&h_sim, "FsCopilot Names", nullptr, 0, 0, 0))) { h_sim = 0; return; }
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_NAMES_ASK", ask);
    (void)SimConnect_CreateClientData(h_sim, ask, sizeof(uint32_t), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, ask, 0, sizeof(uint32_t));
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_NAMES", page);
    (void)SimConnect_CreateClientData(h_sim, page, sizeof(answer), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, page, 0, sizeof(answer));
    (void)SimConnect_RequestClientData(h_sim, ask, ask, ask, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET);
    (void)SimConnect_CallDispatch(h_sim, dispatch, nullptr);
}

extern "C" MSFS_CALLBACK void module_deinit(void)
{
    if (h_sim) (void)SimConnect_Close(h_sim);
    h_sim = 0;
}
