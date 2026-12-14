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

    /// An id for the command at index (from 0) of the ones a handler sends for this event: the same every time the event
    /// is handled again, and different for every policy, handler, event and index. A message id the receiving end can
    /// dedupe on, as long as the handler sends the same commands, in the same order, for the same event
    member this.CommandId(index: int) =
        let identity = String.Join("\u0000", this.Policy, this.Handler, this.EventId.ToString("N"), string index)
        let bytes = SHA256.HashData(Encoding.UTF8.GetBytes identity).[0..15]
        // A version 8 (custom) UUID, of the RFC 9562 variant
        bytes.[6] <- (bytes.[6] &&& 0x0Fuy) ||| 0x80uy
        bytes.[8] <- (bytes.[8] &&& 0x3Fuy) ||| 0x80uy
        Guid(bytes, bigEndian = true)
