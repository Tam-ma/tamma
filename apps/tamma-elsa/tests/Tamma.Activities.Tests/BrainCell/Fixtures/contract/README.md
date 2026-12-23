# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/27a923d9da230491e8a532ec3dcda9a952d72a8e/schemas/contract/brain-protocol-contract.v1.json)
at commit `27a923d` (tamma-brain #111), plus the engine 17 examples (`read_only`, `read_only_steps`), which
tamma-brain still has to take over. It lists what a cell may send the gateway and the gateway passes to the
client unchanged, and the receipts and answers that come back. The gateway, Elsa and Desktop each check it in their own CI.

To add a step field, call type or enum value: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.
