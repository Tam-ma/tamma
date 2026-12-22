# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied unchanged from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/f30f26a40d471882ea7b3c9549c9d70da78527e3/schemas/contract/brain-protocol-contract.v1.json)
at commit `f30f26a`. It lists what a cell may send the gateway and the gateway passes to the
client unchanged. The gateway, Elsa and Desktop each check it in their own CI.

To add a step field or call type: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.
