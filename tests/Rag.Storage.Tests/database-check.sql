\set ON_ERROR_STOP on
BEGIN;
CREATE EXTENSION IF NOT EXISTS vector;
CREATE TEMP TABLE rag_check_settings (
    singleton boolean PRIMARY KEY CHECK (singleton),
    model text NOT NULL,
    dimensions integer NOT NULL CHECK (dimensions BETWEEN 1 AND 16000),
    UNIQUE (singleton, model, dimensions)
);
CREATE TEMP TABLE rag_check_chunks (
    source_id text NOT NULL,
    ordinal integer NOT NULL CHECK (ordinal >= 0),
    content text NOT NULL,
    embedding vector NOT NULL,
    singleton boolean NOT NULL DEFAULT true CHECK (singleton),
    model text NOT NULL,
    dimensions integer NOT NULL,
    PRIMARY KEY (source_id, ordinal),
    FOREIGN KEY (singleton, model, dimensions)
        REFERENCES rag_check_settings (singleton, model, dimensions),
    CHECK (vector_dims(embedding) = dimensions)
);
INSERT INTO rag_check_settings VALUES (true, 'model-a', 3);
INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
VALUES ('source-a', 0, 'first', '[1,0,0]', 'model-a', 3),
       ('source-a', 1, 'diagonal', '[1,1,0]', 'model-a', 3),
       ('source-b', 0, 'orthogonal', '[0,1,0]', 'model-a', 3);
DO $$
DECLARE ordered text[]; dist double precision;
BEGIN
    SELECT array_agg(content ORDER BY embedding <=> '[1,0,0]'::vector)
    INTO ordered FROM rag_check_chunks;
    IF ordered <> ARRAY['first','diagonal','orthogonal'] THEN
        RAISE EXCEPTION 'cosine ordering failed';
    END IF;
    SELECT embedding <=> '[1,0,0]'::vector INTO dist
    FROM rag_check_chunks WHERE content = 'diagonal';
    IF abs(dist - (1 - 1 / sqrt(2.0))) > 0.00001 THEN
        RAISE EXCEPTION 'distance failed';
    END IF;
    DELETE FROM rag_check_chunks WHERE source_id = 'source-a';
    INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
    VALUES ('source-a', 0, 'replacement', '[1,0,0]', 'model-a', 3);
    BEGIN
        DELETE FROM rag_check_chunks WHERE source_id = 'source-a';
        INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
        VALUES ('source-a', 0, 'new', '[1,0,0]', 'model-a', 3);
        INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
        VALUES ('source-a', 0, 'duplicate', '[1,0,0]', 'model-a', 3);
        RAISE EXCEPTION 'expected duplicate failure';
    EXCEPTION WHEN unique_violation THEN NULL;
    END;
    IF NOT EXISTS (SELECT 1 FROM rag_check_chunks WHERE source_id = 'source-a' AND content = 'replacement')
       OR NOT EXISTS (SELECT 1 FROM rag_check_chunks WHERE source_id = 'source-b') THEN
        RAISE EXCEPTION 'rollback or source isolation failed';
    END IF;
    BEGIN
        INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
        VALUES ('bad-model', 0, 'bad', '[1,0,0]', 'model-b', 3);
        RAISE EXCEPTION 'expected model mismatch';
    EXCEPTION WHEN foreign_key_violation THEN NULL;
    END;
    BEGIN
        INSERT INTO rag_check_chunks (source_id, ordinal, content, embedding, model, dimensions)
        VALUES ('bad-dim', 0, 'bad', '[1,0]', 'model-a', 3);
        RAISE EXCEPTION 'expected dimension mismatch';
    EXCEPTION WHEN check_violation THEN NULL;
    END;
END $$;
SELECT 'PASS SQL cosine order, source replacement, rollback and identity/dimension constraints' AS result;
ROLLBACK;
