/*
  Downloads page - "Download All" / "Download Merged PDF" in bulk.

  Adds:
    1. dbo.stpr_TradeWeb_DownloadAll  - returns up to 100 documents in one call
    2. tbl_GenericAPIDefinition row   - routes  ActionName "TradeWeb" / Option "DownloadAll"
                                        on api/main/tradeweb to the new proc

  Does NOT touch stpr_APICommanProcedure / stpr_Rpt_GridReports / stpr_Rpt_OtherReports.
  The single-file "Download" option keeps working exactly as before.

  Request (X_Filter):
    <DocumentNos>1201/Equity/Derivative/C0001/N,1202/Equity/Derivative/C0002/Y</DocumentNos>
    <ESignatureOnly>Y</ESignatureOnly>   (optional: forces the signed copy for every document)
    Each item is the grid's "Document No" exactly as the Download list returns it:
    {dd_srno}/{Equity|Commodity}/Derivative/{client code}/{Y|N}, the last part choosing
    dd_signature (Y) or dd_document (N), same as the single-file download.

  Response (rs0), one row per requested document, in request order:
    DocumentNo, FileName, Base64, Status ('S' / 'E'), Message

  Compared with calling Option "Download" once per file, this:
    - builds the user's client-access list once per call instead of once per file
      (and checks every document against it; the single-file Equity lookup does not)
    - finds rows by dd_srno IN (...)  -> clustered PK seek, instead of
      WHERE CAST(dd_srno ...) + ... = '...'  -> full scan, per file, per e-sign DB
    - stops looking in archive DBs once a document has been found
    - is registered with IsDebugEnabled = 'N', so the API does not copy every
      Base64 file into the request log table

  Compatible with database compatibility level 100 (no TRY_CAST / STRING_SPLIT).
*/

IF OBJECT_ID('dbo.stpr_TradeWeb_DownloadAll', 'P') IS NOT NULL
  DROP PROCEDURE dbo.stpr_TradeWeb_DownloadAll
GO

CREATE PROCEDURE dbo.stpr_TradeWeb_DownloadAll @dsXml VARCHAR(MAX)
WITH ENCRYPTION
AS
BEGIN
  SET NOCOUNT ON

  DECLARE @MaxDocs INT = 100

  DECLARE @strUserId VARCHAR(50) = '', @strDocumentNos VARCHAR(MAX) = '', @strESignOverride VARCHAR(1) = '',
    @o_ParameterList VARCHAR(MAX) = '', @o_ParameterListXml XML, @strError VARCHAR(1000) = ''

  DECLARE @tbl_Input dbo.tb_ParamList

  CREATE TABLE #docs (
    Position INT, DocumentNo VARCHAR(200), Rest VARCHAR(200), SrNo VARCHAR(30), SrNoNum NUMERIC(18, 0),
    Product VARCHAR(30), ClientCode VARCHAR(50), ESign CHAR(1), Status CHAR(1), Message VARCHAR(500),
    FileName VARCHAR(500), Base64 VARCHAR(MAX)
    )

  /* ---------------- read the request ---------------- */
  IF ISNULL(@dsXml, '') = ''
    SET @strError = 'Please send input parameter(s)'

  IF @strError = ''
  BEGIN
    BEGIN TRY
      EXEC SP_ParameterXMLRep @dsXml, @o_ParameterList OUTPUT

      IF ISNULL(@o_ParameterList, '') <> ''
      BEGIN
        SET @o_ParameterListXml = CAST(@o_ParameterList AS XML)

        INSERT INTO @tbl_Input (ParameterName, ParameterValue, HeaderName, JsonTag)
        SELECT P.value('(ColumnName)[1]', 'VARCHAR(MAX)'), P.value('(ColumnValue)[1]', 'VARCHAR(MAX)'),
          P.value('(MasterTag)[1]', 'VARCHAR(100)'), P.value('(JsonLevel)[1]', 'INT')
        FROM @o_ParameterListXml.nodes('/Parameter') AS X(P)
      END
    END TRY
    BEGIN CATCH
      SET @strError = 'Invalid request: ' + ERROR_MESSAGE()
    END CATCH
  END

  -- UserId is injected by the API from the login token, never trusted from the page.
  SELECT TOP 1 @strUserId = LTRIM(RTRIM(ParameterValue)) FROM @tbl_Input WHERE ParameterName = 'Userid'
  SELECT TOP 1 @strDocumentNos = ParameterValue FROM @tbl_Input WHERE ParameterName = 'DocumentNos'
  SELECT TOP 1 @strESignOverride = LTRIM(RTRIM(ParameterValue)) FROM @tbl_Input WHERE ParameterName = 'ESignatureOnly'

  -- fn_GetClients returns every client for a blank user, so refuse it.
  IF @strError = '' AND ISNULL(@strUserId, '') = ''
    SET @strError = 'User not identified'

  IF @strError = '' AND ISNULL(@strDocumentNos, '') = ''
    SET @strError = 'DocumentNos is empty'

  IF @strError = ''
  BEGIN
    INSERT INTO #docs (Position, DocumentNo)
    SELECT Position, LTRIM(RTRIM(CAST(Value AS VARCHAR(200))))
    FROM dbo.fn_SplitString(@strDocumentNos, ',')
    WHERE LTRIM(RTRIM(Value)) <> ''

    IF NOT EXISTS (SELECT 1 FROM #docs)
      SET @strError = 'DocumentNos is empty'
    ELSE IF (SELECT COUNT(*) FROM #docs) > @MaxDocs
      SET @strError = 'A maximum of ' + CAST(@MaxDocs AS VARCHAR(10)) + ' documents can be requested in one call'
  END

  IF @strError <> ''
  BEGIN
    SELECT DocumentNo = CAST('' AS VARCHAR(200)), FileName = CAST('' AS VARCHAR(500)), Base64 = CAST('' AS VARCHAR(MAX)),
      Status = 'E', Message = @strError
    RETURN
  END

  /* ---------------- parse  {srno}/{product}/{client}/{Y|N} ---------------- */
  UPDATE #docs
  SET ESign = CASE WHEN DocumentNo LIKE '%/[YyNn]' THEN UPPER(RIGHT(DocumentNo, 1)) ELSE 'N' END,
    Rest = CASE WHEN DocumentNo LIKE '%/[YyNn]' THEN LEFT(DocumentNo, LEN(DocumentNo) - 2) ELSE DocumentNo END

  UPDATE #docs
  SET SrNo = CASE WHEN CHARINDEX('/', Rest) > 1 THEN LEFT(Rest, CHARINDEX('/', Rest) - 1) ELSE '' END,
    Product = CASE
      WHEN Rest LIKE '%/Equity/Derivative/%' THEN 'Equity/Derivative'
      WHEN Rest LIKE '%/Commodity/Derivative/%' THEN 'Commodity/Derivative'
      END

  UPDATE #docs
  SET ClientCode = LTRIM(RTRIM(SUBSTRING(Rest, CHARINDEX('/' + Product + '/', Rest) + LEN(Product) + 2, 200)))
  WHERE Product IS NOT NULL

  UPDATE #docs
  SET Status = 'E', Message = 'Invalid document number'
  WHERE Product IS NULL OR ISNULL(ClientCode, '') = '' OR SrNo = '' OR SrNo LIKE '%[^0-9]%' OR LEN(SrNo) > 18

  UPDATE #docs
  SET SrNoNum = CASE WHEN SrNo NOT LIKE '%[^0-9]%' AND LEN(SrNo) BETWEEN 1 AND 18 THEN CAST(SrNo AS NUMERIC(18, 0)) END
  WHERE Status IS NULL

  IF @strESignOverride = 'Y'
    UPDATE #docs SET ESign = 'Y'

  /* ---------------- access check: once per call ---------------- */
  CREATE TABLE #clients (Client_Code VARCHAR(50))

  INSERT INTO #clients (Client_Code)
  SELECT DISTINCT LTRIM(RTRIM(Client_Code))
  FROM dbo.fn_GetClients(@strUserId, '', '')
  WHERE Client_Code IS NOT NULL

  UPDATE d
  SET Status = 'E', Message = 'Not permitted for this user'
  FROM #docs d
  WHERE d.Status IS NULL AND NOT EXISTS (SELECT 1 FROM #clients c WHERE c.Client_Code = d.ClientCode)

  /* ---------------- e-sign databases, in the order the single-file download searches them ---------------- */
  CREATE TABLE #src (SrcOrder INT IDENTITY(1, 1), Product VARCHAR(30), ServerName VARCHAR(100), DbName VARCHAR(100), OwnerName VARCHAR(100))

  INSERT INTO #src (Product, ServerName, DbName, OwnerName)
  SELECT 'Equity/Derivative', LTRIM(RTRIM(ISNULL(OP_Server, ''))), LTRIM(RTRIM(OP_DataBase)),
    ISNULL(NULLIF(LTRIM(RTRIM(OP_Owner)), ''), 'dbo')
  FROM Other_Products(NOLOCK)
  WHERE OP_Product = 'ESIGN-TRADEPLUS' AND OP_Status = 'A' AND LTRIM(RTRIM(ISNULL(OP_DataBase, ''))) <> ''

  INSERT INTO #src (Product, ServerName, DbName, OwnerName)
  SELECT 'Equity/Derivative', LTRIM(RTRIM(ISNULL(OP_Server, ''))), LTRIM(RTRIM(OP_DataBase)),
    ISNULL(NULLIF(LTRIM(RTRIM(OP_Owner)), ''), 'dbo')
  FROM Other_Products(NOLOCK)
  WHERE OP_Product LIKE 'TPLUSESIGN%' AND OP_Status = 'A' AND LTRIM(RTRIM(ISNULL(OP_DataBase, ''))) <> ''
  ORDER BY OP_Product

  -- Commodity e-sign DB comes from WebParameter CommexES = 'server/database/owner'
  DECLARE @CommexES VARCHAR(MAX) = '', @strCServer VARCHAR(100) = '', @strCDb VARCHAR(100) = '', @strCOwner VARCHAR(100) = ''

  SELECT @CommexES = ISNULL(sp_sysvalue, '') FROM WebParameter(NOLOCK) WHERE sp_parmcd = 'CommexES'

  IF @CommexES <> ''
  BEGIN
    SELECT @strCServer = LTRIM(RTRIM(CAST(Value AS VARCHAR(100)))) FROM dbo.fn_SplitString(@CommexES, '/') WHERE Position = 1
    SELECT @strCDb = LTRIM(RTRIM(CAST(Value AS VARCHAR(100)))) FROM dbo.fn_SplitString(@CommexES, '/') WHERE Position = 2
    SELECT @strCOwner = LTRIM(RTRIM(CAST(Value AS VARCHAR(100)))) FROM dbo.fn_SplitString(@CommexES, '/') WHERE Position = 3

    IF ISNULL(@strCDb, '') <> ''
      INSERT INTO #src (Product, ServerName, DbName, OwnerName)
      VALUES ('Commodity/Derivative', ISNULL(@strCServer, ''), @strCDb, ISNULL(NULLIF(@strCOwner, ''), 'dbo'))
  END

  /* ---------------- fetch: one PK-seek query per database ---------------- */
  CREATE TABLE #hit (SrNoNum NUMERIC(18, 0), ClientCode VARCHAR(50), FileName VARCHAR(500), Base64 VARCHAR(MAX))

  DECLARE @i INT = 1, @n INT, @p VARCHAR(30), @srv VARCHAR(100), @db VARCHAR(100), @own VARCHAR(100),
    @list VARCHAR(MAX), @sigList VARCHAR(MAX), @from NVARCHAR(500), @sql NVARCHAR(MAX), @lastSourceError VARCHAR(500) = ''

  SELECT @n = MAX(SrcOrder) FROM #src

  WHILE @i <= ISNULL(@n, 0)
  BEGIN
    SELECT @p = Product, @srv = ServerName, @db = DbName, @own = OwnerName FROM #src WHERE SrcOrder = @i

    SET @list = STUFF((
          SELECT DISTINCT ',' + CAST(SrNoNum AS VARCHAR(30))
          FROM #docs WHERE Status IS NULL AND Product = @p
          FOR XML PATH('')
          ), 1, 1, '')

    IF @list IS NOT NULL
    BEGIN
      SET @sigList = STUFF((
            SELECT DISTINCT ',' + CAST(SrNoNum AS VARCHAR(30))
            FROM #docs WHERE Status IS NULL AND Product = @p AND ESign = 'Y'
            FOR XML PATH('')
            ), 1, 1, '')

      -- @list / @sigList hold only validated digits, object names are QUOTENAME-d.
      SET @from = CASE WHEN @srv <> '' THEN QUOTENAME(@srv) + '.' ELSE '' END
        + QUOTENAME(@db) + '.' + QUOTENAME(@own) + '.digital_details'
        + CASE WHEN @srv = '' THEN ' WITH (NOLOCK)' ELSE '' END

      SET @sql = N'SELECT dd_srno, LTRIM(RTRIM(dd_clientcd)),'
        + N' RIGHT(ISNULL(dd_filename, ''''), CHARINDEX(''\'', REVERSE(ISNULL(dd_filename, '''')) + ''\'') - 1),'
        + N' DBO.fnBinaryToBase64(CASE WHEN dd_srno IN (' + ISNULL(@sigList, N'-1') + N')'
        + N' THEN CAST(dd_signature AS VARBINARY(MAX)) ELSE CAST(dd_document AS VARBINARY(MAX)) END)'
        + N' FROM ' + @from
        + N' WHERE dd_srno IN (' + @list + N')'

      BEGIN TRY
        INSERT INTO #hit (SrNoNum, ClientCode, FileName, Base64)
        EXEC (@sql)
      END TRY
      BEGIN CATCH
        -- one unreachable archive must not fail the whole batch
        SET @lastSourceError = @db + ': ' + ERROR_MESSAGE()
      END CATCH

      -- dd_srno is only unique inside one database, so the client code must match too.
      UPDATE d
      SET Status = CASE WHEN ISNULL(h.Base64, '') = '' THEN 'E' ELSE 'S' END,
        Message = CASE WHEN ISNULL(h.Base64, '') = '' THEN 'File content is empty' ELSE '' END,
        FileName = h.FileName, Base64 = h.Base64
      FROM #docs d
      INNER JOIN #hit h ON h.SrNoNum = d.SrNoNum AND h.ClientCode = d.ClientCode
      WHERE d.Status IS NULL AND d.Product = @p

      TRUNCATE TABLE #hit
    END

    SET @i = @i + 1
  END

  UPDATE #docs
  SET Status = 'E',
    Message = 'Document not found' + CASE WHEN @lastSourceError <> '' THEN ' (' + LEFT(@lastSourceError, 400) + ')' ELSE '' END
  WHERE Status IS NULL

  SELECT DocumentNo, FileName = ISNULL(FileName, ''), Base64 = ISNULL(Base64, ''), Status, Message = ISNULL(Message, '')
  FROM #docs
  ORDER BY Position
END
GO

/* ---------------- API route: api/main/tradeweb  ActionName "TradeWeb", Option "DownloadAll" ---------------- */
IF NOT EXISTS (
    SELECT 1 FROM tbl_GenericAPIDefinition
    WHERE ProjectName = 'TradeWebAPI' AND ModuleName = 'TradeWeb' AND FunctionName = 'DownloadAll'
    )
BEGIN
  INSERT INTO tbl_GenericAPIDefinition (
    ProjectName, ModuleName, FunctionName, ProcedureName, IsDebugEnabled, IsActive,
    APIDescription, AppServerFilePath, Owner, UpdateBy, UpdateTimeStamp
    )
  VALUES (
    'TradeWebAPI', 'TradeWeb', 'DownloadAll', 'stpr_TradeWeb_DownloadAll', 'N', 'Y',
    'Downloads page: return up to 100 documents (Base64) in one call', '', '', '', GETDATE()
    )
END
GO
