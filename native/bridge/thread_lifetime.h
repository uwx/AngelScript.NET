#ifndef ASNET_THREAD_LIFETIME_H
#define ASNET_THREAD_LIFETIME_H

#include "../vendor/sdk/angelscript/include/angelscript.h"
#include <mutex>
#include <stdexcept>

// AngelScript requires the first thread-manager creation to be serialized
// before concurrent engines are created. Keep one reference for the DLL's
// lifetime so an engine's destruction cannot race a new engine's creation.
inline void asnet_prepare_threads()
{
    struct lifetime {
        lifetime() {
            if (asPrepareMultithread() < 0)
                throw std::runtime_error("Unable to initialize AngelScript thread support");
        }
        ~lifetime() { asUnprepareMultithread(); }
    };
    static lifetime instance;
    (void)instance;
}

// The upstream add-on lazily initializes a process-static factory with an
// unsynchronized first read. Serialize registrations without taking the
// AngelScript lock used inside the factory itself.
inline std::mutex &asnet_addon_registration_mutex()
{
    static std::mutex mutex;
    return mutex;
}

#endif
