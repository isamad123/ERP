import { dropDatabase } from './sqlite';

const mockDelete = jest.fn();
jest.mock('expo-sqlite', () => ({ deleteDatabaseAsync: (name: string) => mockDelete(name) }));

describe('deleting the database file (R-1802, review L1; FR-HRM-OFF-12)', () => {
  it('a file that is not there is fine; one that is still open or cannot be removed is reported', async () => {
    mockDelete.mockResolvedValueOnce(undefined);
    await expect(dropDatabase('erp.db')).resolves.toBeUndefined();
    // the library's own words (expo-sqlite SQLExceptions.kt)
    mockDelete.mockRejectedValueOnce(new Error("Call to function 'ExpoSQLite.deleteDatabaseAsync' has been rejected. Caused by: Database 'erp.db' not found"));
    await expect(dropDatabase('erp.db')).resolves.toBeUndefined();
    for (const words of ["Unable to delete database 'erp.db' that is currently open. Close it prior to deletion.", "Unable to delete the database file for 'erp.db' database"]) {
      mockDelete.mockRejectedValueOnce(new Error(words));
      await expect(dropDatabase('erp.db')).rejects.toThrow('Unable to delete');
    }
  });
});
