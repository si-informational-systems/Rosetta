namespace SI.Rosetta.Policies

open System
open System.Security.Cryptography
open System.Text

/// The event a policy's handler is handed, the policy and the handler: to trace what the handler does back to them, or
/// to give the commands it sends ids that are the same every time the event is handled again
type PolicyOrigin =
    { /// The policy's name (its type name without "Policy")
      Policy: string
      /// The handler's type name: each of a policy's handlers is handed its own origin
      Handler: string
      /// The event's stored name: its record's [<EventType>] or type name
      EventType: string
      /// The stored event's id, the same on every delivery
      EventId: Guid
      /// The stream the event was stored in: its Aggregate's id
      Stream: string
      /// The event's position in Stream (its event number), from 0
      Position: uint64 }

    static member private IdOf(parts: string[]) =
        let bytes = SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\u0000", parts))).[0..15]
        // A version 8 (custom) UUID, of the RFC 9562 variant
        bytes.[6] <- (bytes.[6] &&& 0x0Fuy) ||| 0x80uy
        bytes.[8] <- (bytes.[8] &&& 0x3Fuy) ||| 0x80uy
        Guid(bytes, bigEndian = true)

    /// An id for the command at index (from 0) of the ones a handler sends for this event: the same every time the event
    /// is handled again, and different for every policy, handler, event and index. Only for commands the event alone
    /// decides: when they come from a query (a read model's list), the same index can name another command on the next
    /// delivery, so use CommandId(key)
    member this.CommandId(index: int) =
        PolicyOrigin.IdOf [| this.Policy; this.Handler; this.EventId.ToString("N"); string index |]

    /// An id for the command a handler sends for this event about key (what the command is for: the id of the Aggregate
    /// it goes to, or of the thing it's about): the same every time the event is handled again, however many commands go
    /// with it and in whatever order, and different for every policy, handler, event and key. Never one CommandId(index)
    /// gives
    member this.CommandId(key: string) =
        if isNull key then nullArg (nameof key)
        PolicyOrigin.IdOf [| this.Policy; this.Handler; this.EventId.ToString("N"); "key"; key |]
