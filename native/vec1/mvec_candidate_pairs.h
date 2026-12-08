/* Transient HNSW candidates: one little-endian i64 ID and binary32 distance per row. */
enum {
  MVEC_PAIRS_ID,
  MVEC_PAIRS_DISTANCE,
  MVEC_PAIRS_BLOB,
  MVEC_PAIRS_STRIDE = 12
};

typedef struct MvecPairsCursor MvecPairsCursor;
struct MvecPairsCursor {
  sqlite3_vtab_cursor base;
  sqlite3_value *pBlob;           /* Owned for the duration of the scan */
  const u8 *aData;
  int nRow;
  int iRow;
};

static int mvecPairsConnect(
  sqlite3 *db,
  void *pAux,
  int argc,
  const char *const *argv,
  sqlite3_vtab **ppVtab,
  char **pzErr
){
  UNUSED_PARAMETER2(pAux, pzErr);
  UNUSED_PARAMETER2(argc, argv);
  int rc = sqlite3_declare_vtab(db,
      "CREATE TABLE x(id INTEGER, distance REAL, pairs BLOB HIDDEN)");
  if( rc==SQLITE_OK ){
    *ppVtab = vec1MallocZero(sizeof(sqlite3_vtab));
    if( *ppVtab==0 ) return SQLITE_NOMEM;
    sqlite3_vtab_config(db, SQLITE_VTAB_INNOCUOUS);
  }
  return rc;
}

static int mvecPairsDisconnect(sqlite3_vtab *pVtab){
  sqlite3_free(pVtab);
  return SQLITE_OK;
}

static int mvecPairsBestIndex(sqlite3_vtab *pVtab, sqlite3_index_info *pInfo){
  UNUSED_PARAMETER(pVtab);
  for(int i=0; i<pInfo->nConstraint; i++){
    const struct sqlite3_index_constraint *p = &pInfo->aConstraint[i];
    if( p->iColumn==MVEC_PAIRS_BLOB && p->op==SQLITE_INDEX_CONSTRAINT_EQ && p->usable ){
      pInfo->aConstraintUsage[i].argvIndex = 1;
      pInfo->aConstraintUsage[i].omit = 1;
      pInfo->estimatedCost = 64;
      pInfo->estimatedRows = 64;
      return SQLITE_OK;
    }
  }
  return SQLITE_CONSTRAINT;
}

static int mvecPairsOpen(sqlite3_vtab *pVtab, sqlite3_vtab_cursor **ppCursor){
  UNUSED_PARAMETER(pVtab);
  *ppCursor = vec1MallocZero(sizeof(MvecPairsCursor));
  return *ppCursor ? SQLITE_OK : SQLITE_NOMEM;
}

static int mvecPairsClose(sqlite3_vtab_cursor *pCursor){
  MvecPairsCursor *p = (MvecPairsCursor*)pCursor;
  sqlite3_value_free(p->pBlob);
  sqlite3_free(p);
  return SQLITE_OK;
}

static int mvecPairsFilter(
  sqlite3_vtab_cursor *pCursor,
  int iPlan,
  const char *zPlan,
  int argc,
  sqlite3_value **argv
){
  MvecPairsCursor *p = (MvecPairsCursor*)pCursor;
  int nByte;
  UNUSED_PARAMETER2(iPlan, zPlan);
  assert( argc==1 );
  UNUSED_PARAMETER(argc);

  sqlite3_value_free(p->pBlob);
  p->pBlob = 0;
  p->aData = 0;
  p->iRow = p->nRow = 0;
  nByte = sqlite3_value_bytes(argv[0]);
  if( sqlite3_value_type(argv[0])!=SQLITE_BLOB || nByte%MVEC_PAIRS_STRIDE ){
    sqlite3_vtab *pTab = pCursor->pVtab;
    sqlite3_free(pTab->zErrMsg);
    pTab->zErrMsg = sqlite3_mprintf("mvec_candidate_pairs requires a BLOB of 12-byte records");
    return SQLITE_MISMATCH;
  }
  p->pBlob = sqlite3_value_dup(argv[0]);
  if( p->pBlob==0 ) return SQLITE_NOMEM;
  p->aData = sqlite3_value_blob(p->pBlob);
  if( nByte && !p->aData ) return SQLITE_NOMEM;
  p->nRow = nByte / MVEC_PAIRS_STRIDE;
  return SQLITE_OK;
}

static int mvecPairsNext(sqlite3_vtab_cursor *pCursor){
  ((MvecPairsCursor*)pCursor)->iRow++;
  return SQLITE_OK;
}

static int mvecPairsEof(sqlite3_vtab_cursor *pCursor){
  MvecPairsCursor *p = (MvecPairsCursor*)pCursor;
  return p->iRow>=p->nRow;
}

static u32 mvecPairsU32(const u8 *a){
  return (u32)a[0] | ((u32)a[1]<<8) | ((u32)a[2]<<16) | ((u32)a[3]<<24);
}

static int mvecPairsColumn(sqlite3_vtab_cursor *pCursor, sqlite3_context *pCtx, int iCol){
  MvecPairsCursor *p = (MvecPairsCursor*)pCursor;
  const u8 *a = &p->aData[p->iRow*MVEC_PAIRS_STRIDE];
  if( iCol==MVEC_PAIRS_ID ){
    u64 bits = mvecPairsU32(a) | ((u64)mvecPairsU32(a+4)<<32);
    i64 id;
    memcpy(&id, &bits, sizeof(id));
    sqlite3_result_int64(pCtx, id);
  }else if( iCol==MVEC_PAIRS_DISTANCE ){
    u32 bits = mvecPairsU32(a+8);
    float distance;
    memcpy(&distance, &bits, sizeof(distance));
    sqlite3_result_double(pCtx, distance);
  }else{
    sqlite3_result_value(pCtx, p->pBlob);
  }
  return SQLITE_OK;
}

static int mvecPairsRowid(sqlite3_vtab_cursor *pCursor, sqlite3_int64 *pRowid){
  *pRowid = (i64)((MvecPairsCursor*)pCursor)->iRow + 1;
  return SQLITE_OK;
}

static const sqlite3_module mvecPairsModule = {
  .iVersion = 1,
  .xConnect = mvecPairsConnect,
  .xBestIndex = mvecPairsBestIndex,
  .xDisconnect = mvecPairsDisconnect,
  .xOpen = mvecPairsOpen,
  .xClose = mvecPairsClose,
  .xFilter = mvecPairsFilter,
  .xNext = mvecPairsNext,
  .xEof = mvecPairsEof,
  .xColumn = mvecPairsColumn,
  .xRowid = mvecPairsRowid,
};
