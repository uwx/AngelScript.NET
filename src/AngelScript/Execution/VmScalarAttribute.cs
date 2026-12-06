namespace AngelScript.Execution;

// Marks an opcode handler that only reads and writes VM registers, the program
// counter, stack and frame slots, and memory addressed by its operands. It may
// fail the run, but must not call script or host functions, enter or leave
// frames, poll requests, or enqueue release, sweep or array continuations. The
// generated dispatchers skip the instruction-boundary service check after it.
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class VmScalarAttribute : Attribute;
