window.formatSpecs = (specs) => {
  if (!specs) return [];
  return [
    { label: 'BIOS version', value: specs.biosVersion },
    { label: 'Motherboard', value: specs.motherboard },
    { label: 'DIMM slots', value: specs.ramSlotsJson },
    { label: 'Storage', value: specs.storageJson },
    { label: 'NICs', value: specs.nicsJson },
    { label: 'OS license', value: specs.osLicenseInfo },
    { label: 'Inventory notes', value: specs.inventoryNotes },
    { label: 'Collected at', value: specs.collectedAt },
  ];
};
